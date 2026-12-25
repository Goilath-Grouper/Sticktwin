// StickTwin copy engine. Knows nothing about Windows or the window, so it can be tested on plain files.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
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
        void Write(long offset, byte[] buf, int count);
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
    }

    public class CloneResult
    {
        public long Bytes;
        public long BadSectors;
        public bool Trimmed;
        public bool Verified;
        public TimeSpan Elapsed;
    }

    public class CloneOptions
    {
        public bool Verify = true;
        public bool SkipEmptyEnd;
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
                if (fs <= length) l.UsedEnd = fs;
                return l;
            }
            long end = 0;
            for (int i = 0; i < 4; i++)
            {
                int o = 446 + i * 16;
                if (h[o + 4] == 0) continue;
                if (h[o] != 0 && h[o] != 0x80) return l;
                if (h[o + 4] == 0xEE) return l;       // claims GPT but has no readable header
                long e = ((long)BitConverter.ToUInt32(h, o + 8) + BitConverter.ToUInt32(h, o + 12)) * sectorSize;
                if (e > length) return l;
                end = Math.Max(end, e);
            }
            if (end == 0) return l;
            l.Kind = "MBR"; l.UsedEnd = end;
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
            for (int i = 0; i < num; i++)
            {
                int o = eo + i * (int)esz;
                bool empty = true;
                for (int k = 0; k < 16; k++) if (h[o + k] != 0) { empty = false; break; }
                if (!empty) last = Math.Max(last, BitConverter.ToInt64(h, o + 40));
            }
            long end = (last + 1) * ss;
            if (last < 0 || last > long.MaxValue / ss - 1 || end > length) return;
            l.IsGpt = true; l.Kind = "GPT"; l.UsedEnd = end;
        }

        public static int EntrySectors(byte[] first, int ss)
        {
            long b = (long)BitConverter.ToUInt32(first, ss + 80) * BitConverter.ToUInt32(first, ss + 84);
            return (int)((b + ss - 1) / ss);
        }

        /// <summary>Re-aims the primary table in <paramref name="first"/> at the new size and returns the spare table for the last sectors.</summary>
        public static byte[] Resize(byte[] first, int ss, long diskBytes)
        {
            long n = diskBytes / ss;
            int es = EntrySectors(first, ss);
            int size = (int)BitConverter.ToUInt32(first, ss + 12);
            int entOff = (int)(BitConverter.ToInt64(first, ss + 72) * ss);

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

    public class GzImageSource : ISource
    {
        readonly FileStream f; readonly GZipStream z; long pos;
        public GzImageSource(string path, long length, int sectorSize = 512)
        {
            f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            z = new GZipStream(f, CompressionMode.Decompress);
            Length = length; SectorSize = sectorSize;
        }
        public long Length { get; private set; }
        public int SectorSize { get; private set; }
        public long BadSectors { get { return 0; } }
        public void Read(long offset, byte[] buf, int count)
        {
            if (offset != pos) throw new InvalidOperationException("Compressed images can only be read in order.");
            int got;
            try { got = Streams.Fill(z, buf, count); }
            catch (InvalidDataException e) { throw new CloneException("The compressed image is damaged.", e); }
            if (got != count) throw new CloneException("The compressed image ended too early. It may be incomplete.");
            pos += count;
        }
        public void Dispose() { z.Dispose(); f.Dispose(); }
    }

    public static class Streams
    {
        public static int Fill(Stream s, byte[] buf, int count)
        {
            int n = 0;
            while (n < count) { int r = s.Read(buf, n, count - n); if (r <= 0) break; n += r; }
            return n;
        }

        public static bool IsGz(string path)
        {
            using (var f = File.OpenRead(path)) return f.ReadByte() == 0x1F && f.ReadByte() == 0x8B;
        }

        /// <summary>Unpacks a whole compressed image without saving it: finds its real size and proves it is intact.</summary>
        public static long MeasureGz(string path, IProgress<Progress> progress, CancellationToken cancel)
        {
            var buf = new byte[1 << 20];
            long total = 0; uint isize;
            var meter = new Meter("Checking the image file", progress);
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            {
                if (f.Length < 18) throw new CloneException("The compressed image is empty or damaged.");
                f.Position = f.Length - 4;
                var t = new byte[4]; Fill(f, t, 4); isize = BitConverter.ToUInt32(t, 0);
                f.Position = 0;
                try
                {
                    using (var z = new GZipStream(f, CompressionMode.Decompress, true))
                    {
                        int r;
                        while ((r = z.Read(buf, 0, buf.Length)) > 0)
                        {
                            cancel.ThrowIfCancellationRequested();
                            total += r; meter.Report(f.Position, f.Length);
                        }
                        // Anything left over means a second packed piece that would have been silently dropped.
                        if (f.Length - f.Position > 8) isize = ~(uint)total;
                    }
                }
                catch (InvalidDataException e) { throw new CloneException("The compressed image is damaged.", e); }
            }
            if ((uint)total != isize)
                throw new CloneException("The compressed image is incomplete, or was packed in several pieces. Unpack it to an .img file first and use that.");
            return total;
        }
    }

    /// <summary>Saves to an image file. It is built under a temporary name, so a cancelled copy never looks finished.</summary>
    public class ImageTarget : ITarget
    {
        readonly string path, temp; readonly bool gz;
        FileStream f; Stream w; bool kept;
        public ImageTarget(string path, bool gz)
        {
            this.path = path; this.gz = gz; temp = path + ".partial";
            f = new FileStream(temp, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16);
            w = gz ? (Stream)new GZipStream(f, CompressionLevel.Fastest, true) : f;
        }
        public bool IsDevice { get { return false; } }
        public long Capacity { get { return long.MaxValue; } }
        public int SectorSize { get { return 512; } }
        public void Write(long offset, byte[] buf, int count) { w.Write(buf, 0, count); }
        public void Finish()
        {
            if (gz) w.Dispose();
            f.Flush(true); f.Dispose(); f = null; w = null;
        }
        public ISource OpenForVerify(long length)
        {
            return gz ? (ISource)new GzImageSource(temp, length) : new RawImageSource(temp, 512, length);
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

    public static class Cloner
    {
        public const int Chunk = 4 << 20;

        class Block { public long Offset; public byte[] Data; public int Count; }

        static long RoundUp(long v, long to) { return (v + to - 1) / to * to; }

        public static byte[] ReadHead(ISource src)
        {
            var b = new byte[(int)Math.Min(1 << 20, src.Length)];
            src.Read(0, b, b.Length);
            return b;
        }

        public class Plan { public long CopyLength; public bool FixGpt, Trimmed; }

        /// <summary>Decides how much to copy, or explains why it can't work. Runs before anything is erased.</summary>
        public static Plan MakePlan(byte[] head, long srcLength, int srcSector, ITarget dst, bool skipEmptyEnd)
        {
            if (srcLength <= 0) throw new CloneException("There is nothing to copy: the source is empty.");
            var lay = Layout.Parse(head, head.Length, srcSector, srcLength);
            var plan = new Plan { CopyLength = srcLength };
            if (!dst.IsDevice)
            {
                if (skipEmptyEnd && lay.UsedEnd > 0 && lay.UsedEnd < srcLength) { plan.CopyLength = lay.UsedEnd; plan.Trimmed = true; }
                return plan;
            }
            if (lay.GptSectorSize != 0 && lay.GptSectorSize != dst.SectorSize && !lay.IsIso)
                throw new CloneException("These two drives use different sector sizes, so the copy wouldn't work on this drive. Use a different target.");

            long cap = dst.Capacity;
            if (lay.IsGpt && srcLength != cap)
            {
                // The spare table goes in the last sectors, so stop at the last partition and rebuild it there.
                long tail = (Gpt.EntrySectors(head, srcSector) + 1L) * srcSector;
                if (lay.UsedEnd + tail > cap) throw TooSmall(lay.UsedEnd + tail, cap);
                plan.CopyLength = lay.UsedEnd; plan.FixGpt = true; plan.Trimmed = cap < srcLength || skipEmptyEnd;
                return plan;
            }
            bool trim = lay.UsedEnd > 0 && lay.UsedEnd < srcLength && !lay.IsGpt;
            if (trim && (skipEmptyEnd || srcLength > cap)) { plan.CopyLength = lay.UsedEnd; plan.Trimmed = true; }
            if (RoundUp(plan.CopyLength, dst.SectorSize) > cap) throw TooSmall(plan.CopyLength, cap);
            return plan;
        }

        static CloneException TooSmall(long need, long have)
        {
            return new CloneException("The target USB is too small. It needs " + Text.Size(need) + " but has " + Text.Size(have) + ". Nothing was erased.");
        }

        public static CloneResult Run(ISource src, byte[] head, ITarget dst, CloneOptions opt, IProgress<Progress> progress, CancellationToken cancel)
        {
            var clock = Stopwatch.StartNew();
            var plan = MakePlan(head, src.Length, src.SectorSize, dst, opt.SkipEmptyEnd);
            long len = plan.CopyLength;
            int chunks = (int)((len + Chunk - 1) / Chunk);
            var hashes = new byte[chunks][];
            byte[] first = null, gptTail = null;

            if (dst.IsDevice)
            {
                // Blank the old table first and write the new one last. Until the copy is complete
                // the stick looks empty instead of looking like a working copy.
                cancel.ThrowIfCancellationRequested();
                var zero = new byte[1 << 20];
                dst.Write(0, zero, (int)Math.Min(zero.Length, dst.Capacity));
                long tailAt = Math.Max(RoundUp(len, dst.SectorSize), dst.Capacity - zero.Length);
                if (tailAt < dst.Capacity) dst.Write(tailAt, zero, (int)(dst.Capacity - tailAt));
            }

            var meter = new Meter("Copying", progress);
            meter.Report(0, len, true);
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            using (var full = new BlockingCollection<Block>(3))
            using (var free = new BlockingCollection<byte[]>())
            {
                for (int i = 0; i < 5; i++) free.Add(new byte[Chunk]);
                var reader = Task.Factory.StartNew(() =>
                {
                    try
                    {
                        using (var sha = new SHA256CryptoServiceProvider())
                            for (int i = 0; i < chunks; i++)
                            {
                                var data = free.Take(linked.Token);
                                long off = (long)i * Chunk;
                                int n = (int)Math.Min(Chunk, len - off);
                                src.Read(off, data, n);
                                int padded = dst.IsDevice ? (int)RoundUp(n, dst.SectorSize) : n;
                                Array.Clear(data, n, padded - n);
                                if (i == 0 && plan.FixGpt) gptTail = Gpt.Resize(data, src.SectorSize, dst.Capacity);
                                hashes[i] = sha.ComputeHash(data, 0, padded);
                                full.Add(new Block { Offset = off, Data = data, Count = padded }, linked.Token);
                            }
                    }
                    finally { full.CompleteAdding(); }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

                int firstCount = 0;
                try
                {
                    long done = 0;
                    foreach (var b in full.GetConsumingEnumerable(linked.Token))
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (dst.IsDevice && b.Offset == 0) { first = b.Data; firstCount = b.Count; }
                        else { dst.Write(b.Offset, b.Data, b.Count); free.Add(b.Data); }
                        done += b.Count;
                        meter.Report(Math.Min(done, len), len);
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

                if (gptTail != null) dst.Write(dst.Capacity - gptTail.Length, gptTail, gptTail.Length);
                if (first != null) dst.Write(0, first, firstCount);
            }
            dst.Finish();

            if (opt.Verify)
            {
                var vm = new Meter("Checking the copy", progress);
                long vlen = dst.IsDevice ? RoundUp(len, dst.SectorSize) : len;
                using (var back = dst.OpenForVerify(vlen))
                using (var sha = new SHA256CryptoServiceProvider())
                {
                    var buf = new byte[Chunk];
                    for (int i = 0; i < chunks; i++)
                    {
                        cancel.ThrowIfCancellationRequested();
                        long off = (long)i * Chunk;
                        int n = (int)Math.Min(Chunk, vlen - off);
                        back.Read(off, buf, n);
                        if (back.BadSectors > 0 || !Same(sha.ComputeHash(buf, 0, n), hashes[i])) throw Mismatch(dst, off);
                        vm.Report(off + n, vlen);
                    }
                    if (gptTail != null)
                    {
                        back.Read(dst.Capacity - gptTail.Length, buf, gptTail.Length);
                        for (int i = 0; i < gptTail.Length; i++) if (buf[i] != gptTail[i]) throw Mismatch(dst, dst.Capacity);
                    }
                }
            }
            return new CloneResult { Bytes = len, BadSectors = src.BadSectors, Trimmed = plan.Trimmed, Verified = opt.Verify, Elapsed = clock.Elapsed };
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
