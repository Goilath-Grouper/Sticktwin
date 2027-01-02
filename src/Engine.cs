// StickTwin copy engine. Knows nothing about Windows or the window, so it can be tested on plain files.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace StickTwin
{
    /// <summary>An error whose message is meant to be shown to the person as it is.</summary>
    public class CloneException : Exception
    {
        public CloneException(string message) : base(message) { }
        public CloneException(string message, Exception inner) : base(message, inner) { }
    }

    public interface ISource : IDisposable
    {
        long Length { get; }
        int SectorSize { get; }
        long BadSectors { get; }
        /// <summary>Fills buf[0..count). Calls always move forward through the source.</summary>
        void Read(long offset, byte[] buf, int count);
    }

    public interface ITarget : IDisposable
    {
        bool IsDevice { get; }
        long Capacity { get; }
        int SectorSize { get; }
        void Write(long offset, byte[] buf, int at, int count);
        /// <summary>Everything is written: push it out of any buffers.</summary>
        void Finish();
        ISource OpenForVerify(long length);
    }

    public class Progress
    {
        public string Phase;
        public long Done, Total;
        public double BytesPerSecond;
        public TimeSpan? Left;
        public bool Plain;           // Done and Total aren't bytes
    }

    public class DestResult
    {
        public string Name = "", Error;
        public bool Trimmed, Verified, Grown;
        public string GrowNote;
    }

    public class CloneResult
    {
        public long Bytes, BadSectors;
        public bool InUse;
        public TimeSpan Elapsed;
        public List<DestResult> Dests = new List<DestResult>();
    }

    public class CloneOptions
    {
        public bool Verify = true;
        /// <summary>Leave out free space inside partitions, and everything after the last one.</summary>
        public bool UsedOnly;
        /// <summary>Stretch the last partition over a bigger target.</summary>
        public bool Grow;
    }

    public class Partition
    {
        public int Slot;            // position in the partition table, or -1 when there is no table
        public long Start, Length;
        public bool Extended;
    }

    /// <summary>What the first few megabytes say about how the disk is laid out.</summary>
    public class Layout
    {
        public string Kind = "Unknown";
        /// <summary>End of the last partition in bytes, or -1 when the whole thing has to be copied.</summary>
        public long UsedEnd = -1;
        public bool IsGpt;
        public int GptSectorSize;
        public bool IsIso;
        public bool HasBootCode;
        public List<Partition> Parts = new List<Partition>();

        public static Layout Parse(byte[] h, int count, int sectorSize, long length)
        {
            var l = new Layout();
            if (count < 512) return l;
            bool sig = h[510] == 0x55 && h[511] == 0xAA;
            l.HasBootCode = sig;
            if (count >= 32774 && Encoding.ASCII.GetString(h, 32769, 5) == "CD001")
            {
                // Disc images can keep data outside any partition, so never trim them.
                l.IsIso = true; l.Kind = "ISO"; return l;
            }
            foreach (int ss in new[] { 512, 4096 })
            {
                if (count < ss * 2 || Encoding.ASCII.GetString(h, ss, 8) != "EFI PART") continue;
                l.GptSectorSize = ss;
                if (ss == sectorSize) Gpt.Describe(h, count, ss, length, l);
                return l;
            }
            if (!sig) return l;

            long fs = FileSystemEnd(h);
            if (fs > 0)
            {
                l.Kind = "No partitions";
                if (fs <= length) { l.UsedEnd = fs; l.Parts.Add(new Partition { Slot = -1, Start = 0, Length = fs }); }
                return l;
            }
            long end = 0;
            var parts = new List<Partition>();
            for (int i = 0; i < 4; i++)
            {
                int o = 446 + i * 16;
                if (h[o + 4] == 0) continue;
                if (h[o] != 0 && h[o] != 0x80) return l;
                if (h[o + 4] == 0xEE) return l;       // claims GPT but has no readable header
                long e = ((long)BitConverter.ToUInt32(h, o + 8) + BitConverter.ToUInt32(h, o + 12)) * sectorSize;
                if (e > length) return l;
                long st = (long)BitConverter.ToUInt32(h, o + 8) * sectorSize;
                parts.Add(new Partition { Slot = i, Start = st, Length = e - st, Extended = h[o + 4] == 5 || h[o + 4] == 15 || h[o + 4] == 0x85 });
                end = Math.Max(end, e);
            }
            if (end == 0) return l;
            l.Kind = "MBR"; l.UsedEnd = end; l.Parts = parts;
            return l;
        }

        static long FileSystemEnd(byte[] h)
        {
            string oem = Encoding.ASCII.GetString(h, 3, 8);
            if (oem == "EXFAT   ")
                return BitConverter.ToInt64(h, 72) << h[108];
            int bps = BitConverter.ToUInt16(h, 11);
            if (bps != 512 && bps != 1024 && bps != 2048 && bps != 4096) return 0;
            if (oem == "NTFS    ")
                return (BitConverter.ToInt64(h, 40) + 1) * bps;   // +1: spare boot sector at the end
            string f32 = Encoding.ASCII.GetString(h, 82, 5), f16 = Encoding.ASCII.GetString(h, 54, 3);
            if (f32 == "FAT32" || f16 == "FAT")
            {
                long n = BitConverter.ToUInt16(h, 19);
                if (n == 0) n = BitConverter.ToUInt32(h, 32);
                return n * bps;
            }
            return 0;
        }
    }

    /// <summary>GPT disks keep a second copy of the table in the last sectors, so it has to move when the size changes.</summary>
    public static class Gpt
    {
        static readonly uint[] Table = MakeTable();
        static uint[] MakeTable()
        {
            var t = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                t[i] = c;
            }
            return t;
        }
        public static uint Crc32(byte[] b, int off, int n)
        {
            uint c = 0xFFFFFFFF;
            for (int i = 0; i < n; i++) c = Table[(c ^ b[off + i]) & 0xFF] ^ (c >> 8);
            return ~c;
        }
        static void Put32(byte[] b, int o, uint v) { BitConverter.GetBytes(v).CopyTo(b, o); }
        static void Put64(byte[] b, int o, long v) { BitConverter.GetBytes(v).CopyTo(b, o); }

        public static void Describe(byte[] h, int count, int ss, long length, Layout l)
        {
            int size = (int)Math.Min(BitConverter.ToUInt32(h, ss + 12), 100000);
            if (size < 92 || size > ss) return;
            var hdr = new byte[size];
            Array.Copy(h, ss, hdr, 0, size);
            uint want = BitConverter.ToUInt32(hdr, 16);
            Put32(hdr, 16, 0);
            if (Crc32(hdr, 0, size) != want) return;
            long entLba = BitConverter.ToInt64(h, ss + 72);
            uint num = BitConverter.ToUInt32(h, ss + 80), esz = BitConverter.ToUInt32(h, ss + 84);
            if (num == 0 || num > 1024 || esz < 128 || esz > 1024 || entLba < 2) return;
            long bytes = (long)num * esz;
            if (entLba > count || entLba * ss + bytes > count) return;
            int eo = (int)(entLba * ss);
            if (Crc32(h, eo, (int)bytes) != BitConverter.ToUInt32(h, ss + 88)) return;
            long last = BitConverter.ToInt64(h, ss + 40) - 1;     // first usable, minus one
            var parts = new List<Partition>();
            for (int i = 0; i < num; i++)
            {
                int o = eo + i * (int)esz;
                bool empty = true;
                for (int k = 0; k < 16; k++) if (h[o + k] != 0) { empty = false; break; }
                if (empty) continue;
                long a = BitConverter.ToInt64(h, o + 32), b = BitConverter.ToInt64(h, o + 40);
                if (a < 1 || b < a || b > length / ss) return;
                parts.Add(new Partition { Slot = i, Start = a * ss, Length = (b - a + 1) * ss });
                last = Math.Max(last, b);
            }
            long end = (last + 1) * ss;
            if (last < 0 || last > long.MaxValue / ss - 1 || end > length) return;
            l.IsGpt = true; l.Kind = "GPT"; l.UsedEnd = end; l.Parts = parts;
        }

        public static int EntrySectors(byte[] first, int ss)
        {
            long b = (long)BitConverter.ToUInt32(first, ss + 80) * BitConverter.ToUInt32(first, ss + 84);
            return (int)((b + ss - 1) / ss);
        }

        /// <summary>Re-aims the primary table in <paramref name="first"/> at the new size and returns the spare table for the last sectors.</summary>
        public static byte[] Resize(byte[] first, int ss, long diskBytes, int growSlot = -1, long newEnd = 0)
        {
            long n = diskBytes / ss;
            int es = EntrySectors(first, ss);
            int size = (int)BitConverter.ToUInt32(first, ss + 12);
            int entOff = (int)(BitConverter.ToInt64(first, ss + 72) * ss);

            if (growSlot >= 0)
            {
                int num = (int)BitConverter.ToUInt32(first, ss + 80), esz = (int)BitConverter.ToUInt32(first, ss + 84);
                Put64(first, entOff + growSlot * esz + 40, newEnd / ss - 1);
                Put32(first, ss + 88, Crc32(first, entOff, num * esz));
            }
            Put64(first, ss + 32, n - 1);
            Put64(first, ss + 48, n - 2 - es);
            Put32(first, ss + 16, 0);
            Put32(first, ss + 16, Crc32(first, ss, size));
            for (int i = 0; i < 4; i++)
            {
                int o = 446 + 16 * i;
                if (first[o + 4] == 0xEE && BitConverter.ToUInt32(first, o + 8) == 1)
                    Put32(first, o + 12, (uint)Math.Min(n - 1, 0xFFFFFFFFL));
            }

            var tail = new byte[(es + 1) * ss];
            Array.Copy(first, entOff, tail, 0, es * ss);
            int h = es * ss;
            Array.Copy(first, ss, tail, h, ss);
            Put64(tail, h + 24, n - 1);
            Put64(tail, h + 32, 1);
            Put64(tail, h + 72, n - 1 - es);
            Put32(tail, h + 16, 0);
            Put32(tail, h + 16, Crc32(tail, h, size));
            return tail;
        }
    }

    // ---------------------------------------------------------------- image files

    public class RawImageSource : ISource
    {
        readonly FileStream f;
        public RawImageSource(string path, int sectorSize = 512, long length = -1)
        {
            f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
            Length = length < 0 ? f.Length : length;
            SectorSize = sectorSize;
        }
        public long Length { get; private set; }
        public int SectorSize { get; private set; }
        public long BadSectors { get { return 0; } }
        public void Read(long offset, byte[] buf, int count)
        {
            f.Position = offset;
            if (Streams.Fill(f, buf, count) != count) throw new CloneException("The image file ended too early. It may be incomplete.");
        }
        public void Dispose() { f.Dispose(); }
    }

    /// <summary>An image that has to be unpacked (and maybe unlocked) as it is read.</summary>
    public class PackedSource : ISource
    {
        readonly Stream z; long pos;
        public PackedSource(string path, string password, long length, int sectorSize = 512)
        {
            z = ImageFile.OpenUnpacked(path, password); Length = length; SectorSize = sectorSize;
        }
        public long Length { get; private set; }
        public int SectorSize { get; private set; }
        public long BadSectors { get { return 0; } }
        public void Read(long offset, byte[] buf, int count)
        {
            if (offset < pos) throw new InvalidOperationException("Compressed images can only be read in order.");
            try
            {
                while (pos < offset)
                {
                    var skip = new byte[(int)Math.Min(1 << 20, offset - pos)];
                    if (Streams.Fill(z, skip, skip.Length) != skip.Length) break;
                    pos += skip.Length;
                }
                if (Streams.Fill(z, buf, count) != count) throw new CloneException("The image ended too early. It may be incomplete.");
            }
            catch (InvalidDataException e) { throw new CloneException("The compressed image is damaged.", e); }
            pos += count;
        }
        public void Dispose() { z.Dispose(); }
    }

    public static class Streams
    {
        public static int Fill(Stream s, byte[] buf, int count)
        {
            int n = 0;
            while (n < count) { int r = s.Read(buf, n, count - n); if (r <= 0) break; n += r; }
            return n;
        }
    }

    public enum ImageKind { Raw, Gz, Locked, Set }

    public static class ImageFile
    {
        public static ImageKind KindOf(string path)
        {
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var b = new byte[8]; int n = Streams.Fill(f, b, 8);
                if (n == 8 && Encoding.ASCII.GetString(b) == LockStream.Magic) return ImageKind.Locked; if (n == 8 && Encoding.ASCII.GetString(b) == Sets.Magic) return ImageKind.Set;
                return n >= 2 && b[0] == 0x1F && b[1] == 0x8B ? ImageKind.Gz : ImageKind.Raw;
            }
        }

        class Owned : GZipStream
        {
            readonly Stream under;
            public Owned(Stream s, Stream under) : base(s, CompressionMode.Decompress) { this.under = under; }
            protected override void Dispose(bool d) { base.Dispose(d); if (d) under.Dispose(); }
        }

        public static Stream OpenUnpacked(string path, string password)
        {
            var kind = KindOf(path);
            var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            try { return kind == ImageKind.Raw ? (Stream)f : new Owned(kind == ImageKind.Locked ? (Stream)new UnlockStream(f, password) : f, f); }
            catch { f.Dispose(); throw; }
        }

        public static ISource Open(string path, string password, long length, int sectorSize)
        {
            var k = KindOf(path); return k == ImageKind.Set ? new SetSource(path, sectorSize) : k == ImageKind.Raw ? (ISource)new RawImageSource(path, sectorSize) : new PackedSource(path, password, length, sectorSize);
        }

        /// <summary>Finds the real size of an image. Packed ones are read right through, which also proves they are intact.
        /// With <paramref name="saveTo"/> the unpacked image is kept there.</summary>
        public static long Measure(string path, string password, IProgress<Progress> progress, CancellationToken cancel, string saveTo = null)
        {
            var kind = KindOf(path);
            if (kind == ImageKind.Raw) return new FileInfo(path).Length; if (kind == ImageKind.Set) using (var s = new SetSource(path)) return s.Length;
            var buf = new byte[1 << 20];
            long total = 0; uint isize = 0;
            var meter = new Meter("Checking the image file", progress);
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            using (var o = saveTo == null ? null : File.Create(saveTo))
            {
                if (f.Length < 18) throw new CloneException("The compressed image is empty or damaged.");
                if (kind == ImageKind.Gz)
                {
                    f.Position = f.Length - 4;
                    var t = new byte[4]; Streams.Fill(f, t, 4); isize = BitConverter.ToUInt32(t, 0);
                    f.Position = 0;
                }
                try
                {
                    var from = kind == ImageKind.Locked ? (Stream)new UnlockStream(f, password) : f;
                    using (var z = new GZipStream(from, CompressionMode.Decompress, true))
                    {
                        int n;
                        while ((n = z.Read(buf, 0, buf.Length)) > 0)
                        {
                            cancel.ThrowIfCancellationRequested();
                            if (o != null) o.Write(buf, 0, n);
                            total += n; meter.Report(f.Position, f.Length);
                        }
                    }
                    if (kind == ImageKind.Locked) while (from.Read(buf, 0, buf.Length) > 0) { }   // reach the end mark
                    // Anything left over means a second packed piece that would have been silently dropped.
                    else if (f.Length - f.Position > 8) isize = ~(uint)total;
                }
                catch (InvalidDataException e) { throw new CloneException("The compressed image is damaged.", e); }
            }
            if (kind == ImageKind.Gz && (uint)total != isize)
                throw new CloneException("The compressed image is incomplete, or was packed in several pieces. Unpack it to an .img file first and use that.");
            return total;
        }
    }

    /// <summary>Saves to an image file. It is built under a temporary name, so a cancelled copy never looks finished.</summary>
    public class ImageTarget : ITarget
    {
        readonly string path, temp, password; readonly bool gz;
        FileStream f; Stream w, lockw; bool kept;
        public ImageTarget(string path, bool gz, string password = null)
        {
            this.path = path; this.password = password; this.gz = gz || password != null; temp = path + ".partial";
            f = new FileStream(temp, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16);
            if (password != null) lockw = new LockStream(f, password);
            w = this.gz ? (Stream)new GZipStream(lockw ?? f, CompressionLevel.Fastest, true) : f;
        }
        public bool IsDevice { get { return false; } }
        public long Capacity { get { return long.MaxValue; } }
        public int SectorSize { get { return 512; } }
        public void Write(long offset, byte[] buf, int at, int count) { w.Write(buf, at, count); }
        public void Finish()
        {
            if (gz) w.Dispose();
            if (lockw != null) lockw.Dispose();
            f.Flush(true); f.Dispose(); f = null; w = null; lockw = null;
        }
        public ISource OpenForVerify(long length)
        {
            return gz ? (ISource)new PackedSource(temp, password, length) : new RawImageSource(temp, 512, length);
        }
        /// <summary>The copy is good: give it its real name.</summary>
        public void Keep()
        {
            if (File.Exists(path)) File.Delete(path);
            File.Move(temp, path); kept = true;
        }
        public void Dispose()
        {
            try { if (w != null && w != f) w.Dispose(); } catch (IOException) { }
            try { if (f != null) f.Dispose(); } catch (IOException) { }
            if (!kept) try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // ---------------------------------------------------------------- copying

    public class Meter
    {
        readonly string phase; readonly IProgress<Progress> sink; readonly Stopwatch sw = Stopwatch.StartNew();
        long lastMs = -1000, winMs, winBytes; double speed;
        public Meter(string phase, IProgress<Progress> sink) { this.phase = phase; this.sink = sink; }
        public void Report(long done, long total, bool force = false)
        {
            long ms = sw.ElapsedMilliseconds;
            if (!force && ms - lastMs < 200 && done < total) return;
            lastMs = ms;
            if (ms - winMs >= 1000)
            {
                double now = (done - winBytes) * 1000.0 / (ms - winMs);
                speed = speed <= 0 ? now : speed * 0.8 + now * 0.2;
                winMs = ms; winBytes = done;
            }
            if (sink == null) return;
            var p = new Progress { Phase = phase, Done = done, Total = total, BytesPerSecond = speed };
            if (speed > 0) p.Left = TimeSpan.FromSeconds((total - done) / speed);
            sink.Report(p);
        }
    }

    /// <summary>What is known about the source before anything is written.</summary>
    public class SourceInfo
    {
        public byte[] Head;
        public Layout Layout;
        public UsedMap Map;          // null: copy everything
        public DiskReader Reader;    // only reaches the first few megabytes when the source can't jump around

        public static SourceInfo Look(ISource src, bool canSeek, bool usedOnly)
        {
            var i = new SourceInfo { Head = Cloner.ReadHead(src) };
            i.Layout = Layout.Parse(i.Head, i.Head.Length, src.SectorSize, src.Length);
            if (canSeek) i.Reader = new DiskReader(src);
            else
            {
                var h = new HeadSource(i.Head, src.Length, src.SectorSize); i.Reader = new DiskReader(h);
                var last = i.Layout.Parts.OrderBy(p => p.Start).LastOrDefault();
                if (last != null && last.Start / 65536 * 65536 >= i.Head.Length)
                {
                    long at = last.Start / 65536 * 65536; var b = new byte[(int)Math.Min(1 << 20, src.Length - at)];
                    src.Read(at, b, b.Length); h.Remember(at, b);
                }
            }
            if (usedOnly && canSeek) i.Map = UsedMap.Build(i.Reader, i.Layout, src.Length);
            return i;
        }
    }

    public class Dest
    {
        public ITarget Target; public DestResult Result = new DestResult();
        internal Cloner.Plan Plan; internal byte[][] Hashes; internal byte[] First, GptTail; internal int FirstCount;
        internal SHA256CryptoServiceProvider Sha; internal long Checked;
    }

    public static class Cloner
    {
        public const int Chunk = 4 << 20;

        class Block { public long Offset; public byte[] Data; public int Count; public byte[] Hash; }

        static long RoundUp(long v, long to) { return (v + to - 1) / to * to; }

        public static byte[] ReadHead(ISource src)
        {
            var b = new byte[(int)Math.Min(Chunk, src.Length)];
            src.Read(0, b, b.Length);
            return b;
        }

        public class Plan { public long CopyLength; public bool FixGpt, Trimmed; public GrowPlan Grow; }

        /// <summary>Decides how much to copy, or explains why it can't work. Runs before anything is erased.</summary>
        public static Plan MakePlan(SourceInfo info, long srcLength, int srcSector, ITarget dst, CloneOptions opt, DestResult note)
        {
            if (srcLength <= 0) throw new CloneException("There is nothing to copy: the source is empty.");
            var lay = info.Layout;
            var plan = new Plan { CopyLength = srcLength };
            if (!dst.IsDevice)
            {
                if (opt.UsedOnly && lay.UsedEnd > 0 && lay.UsedEnd < srcLength) { plan.CopyLength = lay.UsedEnd; plan.Trimmed = true; }
                return plan;
            }
            if (lay.GptSectorSize != 0 && lay.GptSectorSize != dst.SectorSize && !lay.IsIso)
                throw new CloneException("These two drives use different sector sizes, so the copy wouldn't work on this drive. Use a different target.");

            long cap = dst.Capacity;
            if (lay.IsGpt && (srcLength != cap || opt.UsedOnly))
            {
                // The spare table goes in the last sectors, so stop at the last partition and rebuild it there.
                long tail = (Gpt.EntrySectors(info.Head, srcSector) + 1L) * srcSector;
                if (lay.UsedEnd + tail > cap) throw TooSmall(lay.UsedEnd + tail, cap);
                plan.CopyLength = lay.UsedEnd; plan.FixGpt = true; plan.Trimmed = true;
            }
            else
            {
                bool trim = lay.UsedEnd > 0 && lay.UsedEnd < srcLength && !lay.IsGpt;
                if (trim && (opt.UsedOnly || srcLength > cap || opt.Grow)) { plan.CopyLength = lay.UsedEnd; plan.Trimmed = true; }
                if (RoundUp(plan.CopyLength, dst.SectorSize) > cap) throw TooSmall(plan.CopyLength, cap);
            }
            if (opt.Grow) plan.Grow = GrowPlan.Make(info, srcSector, dst, out note.GrowNote);
            return plan;
        }

        static CloneException TooSmall(long need, long have)
        {
            return new CloneException("The target USB is too small. It needs " + Text.Size(need) + " but has " + Text.Size(have) + ". Nothing was erased on it.");
        }

        /// <summary>Copies one source to one or more targets at the same time. A target that fails is dropped and the rest carry on.</summary>
        public static CloneResult Run(ISource src, SourceInfo info, List<Dest> dests, CloneOptions opt, IProgress<Progress> progress, CancellationToken cancel)
        {
            var clock = Stopwatch.StartNew();
            foreach (var d in dests.Where(x => x.Result.Error == null))
                try { d.Plan = MakePlan(info, src.Length, src.SectorSize, d.Target, opt, d.Result); d.Sha = new SHA256CryptoServiceProvider(); }
                catch (CloneException e) { d.Result.Error = e.Message; Log.Warn("Can't use this target: " + d.Result.Name + ": " + e.Message); }
            Func<List<Dest>> live = () => dests.Where(x => x.Result.Error == null).ToList();
            StopIfNoneLeft(dests);

            long len = live().Max(d => d.Plan.CopyLength);
            int chunks = (int)((len + Chunk - 1) / Chunk);
            foreach (var d in live()) d.Hashes = new byte[(int)((d.Plan.CopyLength + Chunk - 1) / Chunk)][];
            var map = info.Map ?? UsedMap.Everything(src.Length);
            long work = map.Bytes(0, len); var y = info.Layout;
            Log.Info("Source: " + src.Length + " bytes, sector " + src.SectorSize + ", layout " + y.Kind + (y.HasBootCode ? ", has boot code" : "") + ", ends at " + y.UsedEnd + string.Concat(y.Parts.Select(p => "\n  partition " + (p.Slot + 1) + ": starts " + p.Start + ", length " + p.Length + (p.Extended ? ", extended" : "")).ToArray())
                + "\nCopying " + work + " of " + len + " bytes" + (info.Map == null ? " (everything)" : " (used space only)") + ", check afterwards: " + opt.Verify);
            foreach (var d in live()) Log.Info("Target: " + (d.Result.Name == "" ? d.Target.GetType().Name : d.Result.Name) + ", " + d.Plan.CopyLength + " bytes, move table: " + d.Plan.FixGpt + ", stretch: " + (d.Plan.Grow == null ? "no" + (d.Result.GrowNote == null ? "" : " (" + d.Result.GrowNote + ")") : d.Plan.Grow.Kind + " to " + d.Plan.Grow.NewEnd + ", files moved by " + d.Plan.Grow.ShiftBy));

            cancel.ThrowIfCancellationRequested();
            Each(live(), d =>
            {
                if (!d.Target.IsDevice) return;
                // Blank the old table first and write the new one last. Until the copy is complete
                // the stick looks empty instead of looking like a working copy.
                var zero = new byte[1 << 20]; var t = d.Target;
                t.Write(0, zero, 0, (int)Math.Min(zero.Length, t.Capacity));
                long tailAt = Math.Max(RoundUp(d.Plan.CopyLength, t.SectorSize), t.Capacity - zero.Length);
                if (tailAt < t.Capacity) t.Write(tailAt, zero, 0, (int)(t.Capacity - tailAt));
            });
            StopIfNoneLeft(dests);

            var meter = new Meter("Copying", progress);
            meter.Report(0, work, true);
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            using (var full = new BlockingCollection<Block>(3))
            using (var free = new BlockingCollection<byte[]>())
            {
                for (int i = 0; i < 5; i++) free.Add(new byte[Chunk]);
                var reader = Task.Factory.StartNew(() =>
                {
                    try
                    {
                        var part = new byte[Chunk];
                        using (var sha = new SHA256CryptoServiceProvider())
                            for (int i = 0; i < chunks; i++)
                            {
                                var data = free.Take(linked.Token);
                                long off = (long)i * Chunk;
                                int n = (int)Math.Min(Chunk, len - off);
                                Array.Clear(data, 0, data.Length);
                                foreach (var r in map.Within(off, off + n))
                                {
                                    int c = (int)(r.End - r.Start), at = (int)(r.Start - off);
                                    if (at == 0) { src.Read(off, data, c); if (c < Chunk) Array.Clear(data, c, Chunk - c); }
                                    else { src.Read(r.Start, part, c); Array.Copy(part, 0, data, at, c); }
                                }
                                full.Add(new Block { Offset = off, Data = data, Count = n, Hash = sha.ComputeHash(data, 0, n) }, linked.Token);
                            }
                    }
                    finally { full.CompleteAdding(); }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

                try
                {
                    long done = 0;
                    foreach (var b in full.GetConsumingEnumerable(linked.Token))
                    {
                        cancel.ThrowIfCancellationRequested();
                        Each(live(), d => WriteBlock(d, b, map, src.SectorSize));
                        StopIfNoneLeft(dests);
                        free.Add(b.Data);
                        done += map.Bytes(b.Offset, b.Offset + b.Count);
                        meter.Report(done, work);
                    }
                }
                catch
                {
                    linked.Cancel();
                    try { reader.Wait(); } catch (AggregateException) { }
                    throw;
                }
                try { reader.Wait(); }
                catch (AggregateException e) { throw Unwrap(e); }
                cancel.ThrowIfCancellationRequested();
            }
            Each(live(), d =>
            {
                if (d.GptTail != null) d.Target.Write(d.Target.Capacity - d.GptTail.Length, d.GptTail, 0, d.GptTail.Length);
                if (d.First != null) d.Target.Write(0, d.First, 0, d.FirstCount);
                d.Target.Finish();
            });
            StopIfNoneLeft(dests);

            if (opt.Verify)
            {
                var vm = new Meter("Checking the copy", progress);
                var all = live(); var gate = new object();
                Each(all, d =>
                {
                    Check(d, map, cancel, n => { lock (gate) { d.Checked += n; long m = all.Where(x => x.Result.Error == null).Select(x => x.Checked).DefaultIfEmpty(0).Min(); vm.Report(Math.Min(m, work), work); } });
                    d.Result.Verified = true;
                });
                cancel.ThrowIfCancellationRequested();
                StopIfNoneLeft(dests);
            }
            Each(live(), d => { if (d.Plan.Grow != null) { d.Plan.Grow.Finish(d.Target); d.Result.Grown = true; } });
            StopIfNoneLeft(dests);
            foreach (var d in live()) d.Result.Trimmed = d.Plan.Trimmed;
            return new CloneResult { Bytes = work, BadSectors = src.BadSectors, Elapsed = clock.Elapsed, Dests = dests.Select(d => d.Result).ToList() };
        }

        /// <summary>One target is the simple case: same steps, and problems are thrown.</summary>
        public static CloneResult Run(ISource src, SourceInfo info, ITarget dst, CloneOptions opt, IProgress<Progress> progress, CancellationToken cancel)
        {
            return Run(src, info, new List<Dest> { new Dest { Target = dst } }, opt, progress, cancel);
        }

        static void WriteBlock(Dest d, Block b, UsedMap map, int srcSector)
        {
            long left = d.Plan.CopyLength - b.Offset;
            if (left <= 0) return;
            int i = (int)(b.Offset / Chunk), n = (int)Math.Min(b.Count, left);
            var t = d.Target;
            if (!t.IsDevice) { d.Hashes[i] = b.Hash; t.Write(b.Offset, b.Data, 0, n); if (n != b.Count) d.Hashes[i] = d.Sha.ComputeHash(b.Data, 0, n); return; }
            var data = b.Data;
            if (i == 0)
            {
                d.First = data = (byte[])b.Data.Clone(); d.FirstCount = (int)RoundUp(n, t.SectorSize);
                var g = d.Plan.Grow;
                if (d.Plan.FixGpt) d.GptTail = Gpt.Resize(data, srcSector, t.Capacity, g == null ? -1 : g.Slot, g == null ? 0 : g.NewEnd);
                else if (g != null) g.PatchMbr(data, srcSector);
                // Anything in this first block that moves goes to its new place now; the rest is written at the very end.
                if (g != null && g.ShiftBy > 0 && g.ShiftFrom < n)
                {
                    int at = (int)g.ShiftFrom;
                    t.Write(g.ShiftFrom + g.ShiftBy, data, at, (int)RoundUp(n - at, t.SectorSize)); d.FirstCount = at;
                }
            }
            d.Hashes[i] = i == 0 || n != b.Count ? d.Sha.ComputeHash(data, 0, n) : b.Hash;
            if (i == 0) return;
            foreach (var r in Moves(d, map, b.Offset, n)) t.Write(r.To, data, (int)(r.From - b.Offset), (int)RoundUp(r.Count, t.SectorSize));
        }

        struct Move { public long From, To; public int Count; }

        /// <summary>The used pieces of a block and where each belongs on the target.</summary>
        static IEnumerable<Move> Moves(Dest d, UsedMap map, long off, int n)
        {
            var g = d.Plan.Grow; long cut = g != null && g.ShiftBy > 0 ? g.ShiftFrom : long.MaxValue;
            foreach (var r in off == 0 ? new[] { new Range(0, n) } : map.Within(off, off + n))
            {
                if (r.Start < cut) yield return new Move { From = r.Start, To = r.Start, Count = (int)(Math.Min(r.End, cut) - r.Start) };
                if (r.End > cut) { long a = Math.Max(r.Start, cut); yield return new Move { From = a, To = a + g.ShiftBy, Count = (int)(r.End - a) }; }
            }
        }

        static void Check(Dest d, UsedMap map, CancellationToken cancel, Action<long> step)
        {
            var t = d.Target; long len = d.Plan.CopyLength;
            using (var back = t.OpenForVerify(t.IsDevice ? t.Capacity : len))
            {
                var buf = new byte[Chunk]; var part = new byte[Chunk];
                for (int i = 0; i < d.Hashes.Length; i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    long off = (long)i * Chunk;
                    int n = (int)Math.Min(Chunk, len - off);
                    if (!t.IsDevice) back.Read(off, buf, n);
                    else
                    {
                        Array.Clear(buf, 0, Chunk);
                        foreach (var m in Moves(d, map, off, n)) { back.Read(m.To, part, (int)RoundUp(m.Count, t.SectorSize)); Array.Copy(part, 0, buf, (int)(m.From - off), m.Count); }
                    }
                    if (back.BadSectors > 0 || !Same(d.Sha.ComputeHash(buf, 0, n), d.Hashes[i])) throw Mismatch(t, off);
                    step(map.Bytes(off, off + n));
                }
                if (d.GptTail != null)
                {
                    back.Read(t.Capacity - d.GptTail.Length, buf, d.GptTail.Length);
                    for (int i = 0; i < d.GptTail.Length; i++) if (buf[i] != d.GptTail[i]) throw Mismatch(t, t.Capacity);
                }
            }
        }

        static void Each(List<Dest> list, Action<Dest> work)
        {
            Action<Dest> safe = d =>
            {
                try { work(d); }
                catch (OperationCanceledException) { }        // the caller checks the token
                catch (Exception e) { d.Result.Error = e.Message; Log.Error("This target failed: " + d.Result.Name, e); }
            };
            if (list.Count == 1) safe(list[0]);
            else Task.WaitAll(list.Select(d => Task.Factory.StartNew(() => safe(d), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray());
        }

        static void StopIfNoneLeft(List<Dest> dests)
        {
            if (dests.Any(d => d.Result.Error == null)) return;
            throw new CloneException(dests.Count == 1 ? dests[0].Result.Error : string.Join("\n", dests.Select(d => d.Result.Name + ": " + d.Result.Error).ToArray()));
        }

        static Exception Unwrap(AggregateException e)
        {
            var x = e.Flatten().InnerException;
            if (x is CloneException || x is OperationCanceledException) return x;
            return new CloneException("Copying failed: " + x.Message, x);
        }

        static CloneException Mismatch(ITarget t, long at)
        {
            return new CloneException("The copy doesn't match the original (first difference around " + Text.Size(at) + "). " +
                (t.IsDevice ? "Don't rely on this USB: it may be worn out, or have less space than it claims." : "The image file was not kept. Try saving it to another drive."));
        }

        static bool Same(byte[] a, byte[] b)
        {
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }
    }

    public static class Text
    {
        /// <summary>Sizes the way they are printed on the stick: 1 GB = 1,000,000,000 bytes.</summary>
        public static string Size(long b)
        {
            if (b >= 1000000000000) return (b / 1e12).ToString("0.##") + " TB";
            if (b >= 1000000000) return (b / 1e9).ToString("0.#") + " GB";
            if (b >= 1000000) return (b / 1e6).ToString("0.#") + " MB";
            return (b / 1e3).ToString("0") + " KB";
        }
        public static string Time(TimeSpan t)
        {
            if (t.TotalHours >= 1) return (int)t.TotalHours + " h " + t.Minutes + " min";
            if (t.TotalMinutes >= 1) return t.Minutes + " min " + t.Seconds + " s";
            return Math.Max(1, (int)t.TotalSeconds) + " s";
        }
    }
}
