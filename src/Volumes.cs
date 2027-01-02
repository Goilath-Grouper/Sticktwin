// Reads FAT, exFAT and NTFS straight from a disk or image: which space is used, and the files inside.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace StickTwin
{
    public struct Range { public long Start, End; public Range(long a, long b) { Start = a; End = b; } }

    /// <summary>Stands in for a source that can't jump around: only its first few megabytes can be looked at.</summary>
    public class HeadSource : ISource
    {
        readonly byte[] h;
        long at2 = -1; byte[] h2;
        /// <summary>Also remembers the start of the last partition, which can lie further in.</summary>
        public void Remember(long at, byte[] b) { at2 = at; h2 = b; }
        public HeadSource(byte[] head, long length, int ss) { h = head; Length = length; SectorSize = ss; }
        public long Length { get; private set; } public int SectorSize { get; private set; } public long BadSectors { get { return 0; } }
        public void Read(long o, byte[] b, int n)
        {
            if (at2 >= 0 && o >= at2 && o + n <= at2 + h2.Length) { Array.Copy(h2, o - at2, b, 0, n); return; }
            if (o + n > h.Length) throw new VolumeException("out of reach"); Array.Copy(h, o, b, 0, n);
        }
        public void Dispose() { }
    }

    public class VolumeException : Exception { public VolumeException(string m) : base(m) { } }

    /// <summary>Reads any bytes, whatever the sector size.</summary>
    public class DiskReader
    {
        readonly ISource s; byte[] cache; long cacheAt = -1; const int Block = 65536;
        public DiskReader(ISource s) { this.s = s; }
        public long Length { get { return s.Length; } }
        public ISource Source { get { return s; } }
        public byte[] Read(long off, int n)
        {
            if (off < 0 || n < 0 || off + n > s.Length) throw new VolumeException("points outside the disk");
            var o = new byte[n]; int got = 0;
            while (got < n)
            {
                long b = (off + got) / Block * Block; int inside = (int)(off + got - b);
                if (inside == 0 && n - got >= Block)
                {
                    int big = Math.Min(Cloner.Chunk, (n - got) / Block * Block); var t = new byte[big];
                    s.Read(b, t, big); Array.Copy(t, 0, o, got, big); got += big; continue;
                }
                if (cacheAt != b) { var c = new byte[(int)Math.Min(Block, s.Length - b)]; cacheAt = -1; s.Read(b, c, c.Length); cache = c; cacheAt = b; }
                int k = Math.Min(n - got, cache.Length - inside); Array.Copy(cache, inside, o, got, k); got += k;
            }
            return o;
        }
    }

    public class UsedMap
    {
        readonly List<Range> list = new List<Range>();
        public static UsedMap Everything(long length) { var m = new UsedMap(); m.list.Add(new Range(0, length)); return m; }

        /// <summary>Null when nothing could be left out, so everything gets copied.</summary>
        public static UsedMap Build(DiskReader r, Layout lay, long length)
        {
            if (lay.IsIso || lay.Parts.Count == 0) return null;
            long bad = r.Source.BadSectors;
            long gran = 65536; while (length / gran > 2000000) gran *= 2;
            var raw = new List<Range>(); bool any = false; long at = 0;
            foreach (var p in lay.Parts.OrderBy(x => x.Start))
            {
                if (p.Start > at) raw.Add(new Range(at, p.Start));      // between partitions: keep, boot code lives there
                at = Math.Max(at, p.Start + p.Length);
                int mark = raw.Count;
                try
                {
                    var v = p.Extended ? null : Volume.Open(r, p.Start, p.Length);
                    if (v == null) { raw.Add(new Range(p.Start, p.Start + p.Length)); continue; }
                    foreach (var u in v.Used()) Push(raw, u, gran);
                    any = true;
                }
                catch (VolumeException) { raw.RemoveRange(mark, raw.Count - mark); raw.Add(new Range(p.Start, p.Start + p.Length)); }
            }
            if (at < length) raw.Add(new Range(at, length));
            if (!any || r.Source.BadSectors != bad) return null;       // a damaged table can't be trusted
            var m = new UsedMap();
            foreach (var u in raw.OrderBy(x => x.Start))
            {
                var c = new Range(u.Start / gran * gran, Math.Min(length, (u.End + gran - 1) / gran * gran));
                int n = m.list.Count - 1;
                if (n >= 0 && c.Start <= m.list[n].End + 4 * gran) { if (c.End > m.list[n].End) m.list[n] = new Range(m.list[n].Start, c.End); }
                else m.list.Add(c);
            }
            return m;
        }
        static void Push(List<Range> l, Range u, long gran)
        {
            int n = l.Count - 1;
            if (n >= 0 && u.Start >= l[n].Start && u.Start <= l[n].End + gran) { if (u.End > l[n].End) l[n] = new Range(l[n].Start, u.End); }
            else l.Add(u);
        }
        int First(long a) { int lo = 0, hi = list.Count; while (lo < hi) { int m = (lo + hi) / 2; if (list[m].End <= a) lo = m + 1; else hi = m; } return lo; }
        public IEnumerable<Range> Within(long a, long b)
        {
            for (int i = First(a); i < list.Count && list[i].Start < b; i++) yield return new Range(Math.Max(a, list[i].Start), Math.Min(b, list[i].End));
        }
        public long Bytes(long a, long b) { long n = 0; foreach (var r in Within(a, b)) n += r.End - r.Start; return n; }
    }

    public class Entry
    {
        public string Name = ""; public bool IsDir; public long Size; public DateTime? Modified;
        internal long Cluster; internal bool Contiguous; internal long Id;
    }

    public abstract partial class Volume
    {
        protected DiskReader R; public long Start, Length; public string Kind = "", Label = "";
        protected byte[] Boot; protected bool HeaderOnly;

        /// <summary>Null when the format isn't one of FAT16, FAT32, exFAT or NTFS.</summary>
        public static Volume Open(DiskReader r, long start, long length, bool headerOnly = false)
        {
            if (length < 65536) return null;
            var b = r.Read(start, 512);
            if (b[510] != 0x55 || b[511] != 0xAA) return null;
            string oem = Encoding.ASCII.GetString(b, 3, 8);
            Volume v;
            if (oem == "EXFAT   ") v = new ExFat(); else if (oem == "NTFS    ") v = new Ntfs();
            else if (Encoding.ASCII.GetString(b, 82, 5) == "FAT32" || Encoding.ASCII.GetString(b, 54, 5) == "FAT16") v = new Fat();
            else return null;
            v.R = r; v.Start = start; v.Length = length; v.Boot = b; v.HeaderOnly = headerOnly;
            v.Parse();
            return v;
        }
        protected static void Must(bool ok, string why) { if (!ok) throw new VolumeException(why); }
        protected abstract void Parse();
        /// <summary>Every piece that holds something, in order, as positions on the whole disk.</summary>
        public abstract IEnumerable<Range> Used();
        public abstract Entry Root { get; }
        public abstract List<Entry> List(Entry dir);
        public abstract void Extract(Entry file, Stream to, CancellationToken cancel, Action<long> step);

        protected static ushort U16(byte[] b, int o) { return BitConverter.ToUInt16(b, o); }
        protected static uint U32(byte[] b, int o) { return BitConverter.ToUInt32(b, o); }
        protected static long I64(byte[] b, int o) { return BitConverter.ToInt64(b, o); }
        protected static DateTime? Dos(int date, int time)
        {
            try { return new DateTime(1980 + (date >> 9), (date >> 5) & 15, date & 31, time >> 11, (time >> 5) & 63, Math.Min(59, (time & 31) * 2)); } catch (ArgumentException) { return null; }
        }
        protected IEnumerable<Range> FromBits(IEnumerable<byte[]> bits, long count, long heap, long cluster)
        {
            long i = 0, from = -1;
            foreach (var p in bits)
                foreach (byte b in p)
                {
                    if (i >= count) break;
                    if (b == 0xFF && from >= 0 && i + 8 <= count || b == 0 && from < 0) { i += 8; continue; }
                    for (int k = 0; k < 8 && i < count; k++, i++)
                    {
                        bool on = (b >> k & 1) != 0;
                        if (on && from < 0) from = i;
                        if (!on && from >= 0) { yield return new Range(heap + from * cluster, heap + i * cluster); from = -1; }
                    }
                }
            Must(i >= count, "space map is too short");
            if (from >= 0) yield return new Range(heap + from * cluster, heap + count * cluster);
        }
    }

    /// <summary>What FAT and exFAT share: a heap of clusters chained through a table.</summary>
    public abstract partial class ChainVolume : Volume
    {
        public long FatAt, FatBytes, Heap, Clusters, RootCluster; public int Cluster, Sector; protected int EntrySize = 4;
        byte[] page; long pageAt = -1;
        protected long Next(long c)
        {
            long o = c * EntrySize, p = o / 65536;
            if (pageAt != p) { page = R.Read(FatAt + p * 65536, (int)Math.Min(65536, FatBytes - p * 65536)); pageAt = p; }
            int i = (int)(o % 65536);
            Must(i + EntrySize <= page.Length, "table is too short");
            return EntrySize == 2 ? U16(page, i) : U32(page, i);
        }
        protected abstract bool IsEnd(long next);
        protected long At(long c) { Must(c >= 2 && c < Clusters + 2, "bad cluster number"); return Heap + (c - 2) * Cluster; }
        protected IEnumerable<long> Chain(long first, bool contiguous, long bytes)
        {
            if (first == 0 && bytes <= 0) yield break;
            long want = bytes < 0 ? Clusters : (bytes + Cluster - 1) / Cluster, c = first;
            for (long i = 0; i < want; i++)
            {
                At(c); yield return c;
                if (contiguous) c++;
                else { long n = Next(c); if (IsEnd(n)) { Must(bytes < 0 || i == want - 1, "file is cut short"); yield break; } c = n; }
            }
        }
        protected byte[] ReadChain(long first, bool contiguous, long bytes, long max)
        {
            var ms = new MemoryStream();
            foreach (var c in Chain(first, contiguous, bytes)) { ms.Write(R.Read(At(c), Cluster), 0, Cluster); Must(ms.Length <= max, "folder is too big"); }
            return ms.ToArray();
        }
        public override void Extract(Entry f, Stream to, CancellationToken cancel, Action<long> step)
        {
            long left = f.Size, runAt = -1; int run = 0;
            Action flush = () =>
            {
                if (run == 0) return;
                cancel.ThrowIfCancellationRequested();
                int n = (int)Math.Min(left, run); to.Write(R.Read(runAt, n), 0, n); left -= n; step(n); run = 0;
            };
            foreach (var c in Chain(f.Cluster, f.Contiguous, f.Size))
            {
                long a = At(c);
                if (run > 0 && (a != runAt + run || run + Cluster > Cloner.Chunk)) flush();
                if (run == 0) runAt = a;
                run += Cluster;
            }
            flush();
            Must(left == 0, "file is cut short");
        }
    }

    public partial class Fat : ChainVolume
    {
        public int Reserved, Copies; public long FatSectors, TotalSectors; int rootEntries; long rootAt;
        protected override void Parse()
        {
            var b = Boot;
            Sector = U16(b, 11); int spc = b[13]; Reserved = U16(b, 14); Copies = b[16]; rootEntries = U16(b, 17);
            TotalSectors = U16(b, 19) != 0 ? U16(b, 19) : U32(b, 32); FatSectors = U16(b, 22) != 0 ? U16(b, 22) : U32(b, 36);
            Must((Sector == 512 || Sector == 1024 || Sector == 2048 || Sector == 4096) && spc > 0 && (spc & (spc - 1)) == 0 && Reserved > 0 && Copies >= 1 && Copies <= 2 && FatSectors > 0, "odd FAT header");
            Must(TotalSectors > 0 && TotalSectors * Sector <= Length, "FAT is bigger than its partition");
            Cluster = Sector * spc; FatAt = Start + (long)Reserved * Sector; FatBytes = FatSectors * Sector;
            rootAt = FatAt + Copies * FatBytes; long rootBytes = (rootEntries * 32L + Sector - 1) / Sector * Sector;
            Heap = rootAt + rootBytes; Clusters = (Start + TotalSectors * Sector - Heap) / Cluster;
            Must(Clusters >= 4085, "FAT12 isn't supported");
            bool f32 = Clusters >= 65525; EntrySize = f32 ? 4 : 2; Kind = f32 ? "FAT32" : "FAT16"; RootCluster = f32 ? U32(b, 44) : 0;
            Must(f32 == (rootEntries == 0) && (Clusters + 2) * EntrySize <= FatBytes, "odd FAT header");
            Label = Encoding.ASCII.GetString(b, f32 ? 71 : 43, 11).Trim(); if (Label == "NO NAME") Label = "";
        }
        protected override bool IsEnd(long n) { return EntrySize == 2 ? n >= 0xFFF8 : (n & 0x0FFFFFFF) >= 0x0FFFFFF8; }
        IEnumerable<byte[]> Bits()
        {
            long bad = EntrySize == 2 ? 0xFFF7 : 0x0FFFFFF7;
            for (long c = 2; c < Clusters + 2; )
            {
                int n = (int)Math.Min(1 << 18, Clusters + 2 - c); var t = R.Read(FatAt + c * EntrySize, n * EntrySize); var o = new byte[(n + 7) / 8];
                for (int i = 0; i < n; i++) { long v = EntrySize == 2 ? U16(t, i * 2) : U32(t, i * 4) & 0x0FFFFFFF; if (v != 0 && v != bad) o[i >> 3] |= (byte)(1 << (i & 7)); }
                yield return o; c += n;
            }
        }
        public override IEnumerable<Range> Used()
        {
            yield return new Range(Start, Heap);
            foreach (var r in FromBits(Bits(), Clusters, Heap, Cluster)) yield return r;
            long end = Heap + Clusters * Cluster; if (end < Start + Length) yield return new Range(Start + Length - Math.Min(Start + Length - end, 1 << 20), Start + Length);
        }
        public override Entry Root { get { return new Entry { IsDir = true, Cluster = EntrySize == 4 ? RootCluster : -1 }; } }
        public override List<Entry> List(Entry dir)
        {
            var d = dir.Cluster < 0 ? R.Read(rootAt, rootEntries * 32) : ReadChain(dir.Cluster, false, -1, 64 << 20);
            var l = new List<Entry>(); var lfn = new SortedDictionary<int, string>(); int sum = -1;
            for (int o = 0; o + 32 <= d.Length; o += 32)
            {
                if (d[o] == 0) break;
                if (d[o] == 0xE5) { lfn.Clear(); continue; }
                int attr = d[o + 11];
                if ((attr & 0x3F) == 0x0F)
                {
                    if ((d[o] & 0x40) != 0) { lfn.Clear(); sum = d[o + 13]; }
                    if (d[o + 13] == sum) lfn[d[o] & 0x3F] = Encoding.Unicode.GetString(d, o + 1, 10) + Encoding.Unicode.GetString(d, o + 14, 12) + Encoding.Unicode.GetString(d, o + 28, 4);
                    continue;
                }
                if ((attr & 8) != 0) { lfn.Clear(); continue; }
                int cs = 0; for (int i = 0; i < 11; i++) cs = ((cs >> 1) | ((cs & 1) << 7)) + d[o + i] & 0xFF;
                string name = string.Concat(lfn.Values.ToArray()); int z = name.IndexOf('\0'); if (z >= 0) name = name.Substring(0, z);
                if (name == "" || cs != sum)
                {
                    string n = Encoding.GetEncoding(437).GetString(d, o, 8).TrimEnd(new[] { ' ' }), x = Encoding.GetEncoding(437).GetString(d, o + 8, 3).TrimEnd(new[] { ' ' });
                    if ((d[o + 12] & 8) != 0) n = n.ToLowerInvariant(); if ((d[o + 12] & 16) != 0) x = x.ToLowerInvariant();
                    name = x == "" ? n : n + "." + x;
                }
                lfn.Clear(); sum = -1;
                if (name == "." || name == "..") continue;
                l.Add(new Entry { Name = name, IsDir = (attr & 16) != 0, Size = (attr & 16) != 0 ? 0 : U32(d, o + 28), Modified = Dos(U16(d, o + 24), U16(d, o + 22)),
                    Cluster = U16(d, o + 26) | (EntrySize == 4 ? (long)U16(d, o + 20) << 16 : 0) });
            }
            return l;
        }
    }

    public partial class ExFat : ChainVolume
    {
        public long BitmapCluster, BitmapBytes, BitmapEntryAt; public int Copies;
        protected override void Parse()
        {
            var b = Boot;
            Must(b[108] >= 9 && b[108] <= 12 && b[108] + b[109] <= 25, "odd exFAT header");
            Sector = 1 << b[108]; Cluster = 1 << (b[108] + b[109]); Copies = b[110];
            FatAt = Start + (long)U32(b, 80) * Sector; FatBytes = (long)U32(b, 84) * Sector; Heap = Start + (long)U32(b, 88) * Sector; Clusters = U32(b, 92); RootCluster = U32(b, 96);
            Must(I64(b, 72) > 0 && I64(b, 72) <= Length / Sector && Heap + Clusters * Cluster <= Start + Length && (Clusters + 2) * 4 <= FatBytes && Clusters > 0, "odd exFAT header");
            Must(Copies == 1, "two-table exFAT isn't supported");
            Kind = "exFAT";
            if (!HeaderOnly) FindMap();
        }
        /// <summary>Looks at the copy instead of the original, where the files may start further along.</summary>
        public void MoveTo(DiskReader r, long heap) { R = r; Heap = heap; BitmapCluster = 0; FindMap(); }
        void FindMap()
        {
            foreach (var c in Chain(RootCluster, false, -1))
            {
                var d = R.Read(At(c), Cluster);
                for (int o = 0; o < Cluster; o += 32)
                {
                    if (d[o] == 0) { Must(BitmapCluster != 0, "no space map"); return; }
                    if (d[o] == 0x81 && BitmapCluster == 0) { BitmapCluster = U32(d, o + 20); BitmapBytes = I64(d, o + 24); BitmapEntryAt = At(c) + o; Must(BitmapBytes >= (Clusters + 7) / 8 && BitmapBytes < 1 << 30, "odd space map"); }
                    if (d[o] == 0x83) Label = Encoding.Unicode.GetString(d, o + 2, Math.Min((int)d[o + 1], 11) * 2);
                }
            }
            Must(BitmapCluster != 0, "no space map");
        }
        protected override bool IsEnd(long n) { return n >= 0xFFFFFFF8; }
        public IEnumerable<byte[]> Bits() { long left = BitmapBytes; foreach (var c in Chain(BitmapCluster, false, BitmapBytes)) { int n = (int)Math.Min(left, Cluster); yield return R.Read(At(c), n); left -= n; } }
        public override IEnumerable<Range> Used()
        {
            yield return new Range(Start, Heap);
            foreach (var r in FromBits(Bits(), Clusters, Heap, Cluster)) yield return r;
        }
        public override Entry Root { get { return new Entry { IsDir = true, Cluster = RootCluster, Size = -1 }; } }
        public override List<Entry> List(Entry dir)
        {
            var d = ReadChain(dir.Cluster, dir.Contiguous, dir.Size, 256 << 20); var l = new List<Entry>();
            for (int o = 0; o + 32 <= d.Length; o += 32)
            {
                if (d[o] == 0) break;
                if (d[o] != 0x85) continue;
                int more = d[o + 1]; if (more < 2 || o + 32 * (more + 1) > d.Length || d[o + 32] != 0xC0) continue;
                int s = o + 32, len = d[s + 3]; var name = new StringBuilder();
                for (int i = 2; i <= more; i++) if (d[o + 32 * i] == 0xC1) name.Append(Encoding.Unicode.GetString(d, o + 32 * i + 2, 30));
                bool isDir = (U16(d, o + 4) & 16) != 0; uint t = U32(d, o + 12);
                l.Add(new Entry { Name = name.ToString().Substring(0, Math.Min(len, name.Length)), IsDir = isDir, Size = I64(d, s + 24), Cluster = U32(d, s + 20), Contiguous = (d[s + 1] & 2) != 0, Modified = Dos((int)(t >> 16), (int)(t & 0xFFFF)) });
                o += 32 * more;
            }
            return l;
        }
        // New files can have a valid length shorter than their size; the rest reads as whatever is there, as zeros in Windows. Rare enough to leave.
    }

    public partial class Ntfs : Volume
    {
        int sector, cluster, record; long clusters; List<Run> mft; Dictionary<long, List<Entry>> tree; Dictionary<long, List<Attr>> data;
        struct Run { public long Lcn, Count; }     // Lcn -1: a hole that reads as zeros
        class Attr { public int Flags; public bool Resident; public byte[] Value; public List<Run> Runs; public long Vcn, Size, Valid; }

        protected override void Parse()
        {
            var b = Boot; Kind = "NTFS";
            sector = U16(b, 11); int spc = b[13] > 0x80 ? 1 << (256 - b[13]) : b[13];
            Must((sector == 512 || sector == 1024 || sector == 2048 || sector == 4096) && spc > 0 && (spc & (spc - 1)) == 0 && (long)sector * spc <= 2 << 20, "odd NTFS header");
            cluster = sector * spc; long total = I64(b, 40); Must(total > 0 && total <= Length / sector, "NTFS is bigger than its partition"); clusters = total / spc;
            int rs = (sbyte)b[64]; record = rs < 0 ? 1 << -rs : rs * cluster; Must(record >= 512 && record <= 65536, "odd NTFS header");
            if (HeaderOnly) return;
            var zero = Fix(R.Read(Start + I64(b, 48) * cluster, record)); Must(zero != null, "file table is damaged");
            var at = Attrs(zero); Must(!at.Any(x => x.Key == 0x20), "file table is too scattered");
            mft = at.Where(x => x.Key == 0x80).Select(x => x.Value.Runs).FirstOrDefault(); Must(mft != null, "file table is damaged");
            var vol = Rec(3); if (vol != null) foreach (var a in Attrs(vol)) if (a.Key == 0x60 && a.Value.Resident) Label = Encoding.Unicode.GetString(a.Value.Value);
        }
        byte[] Fix(byte[] r)
        {
            if (Encoding.ASCII.GetString(r, 0, 4) != "FILE") return null;
            int uo = U16(r, 4), n = U16(r, 6);
            for (int i = 1; i < n; i++)
            {
                int e = i * 512 - 2; if (e + 2 > r.Length || uo + i * 2 + 2 > r.Length || U16(r, e) != U16(r, uo)) return null;
                r[e] = r[uo + i * 2]; r[e + 1] = r[uo + i * 2 + 1];
            }
            return r;
        }
        byte[] ReadRuns(List<Run> runs, long off, int n)
        {
            var o = new byte[n]; int got = 0; long pos = 0;
            foreach (var r in runs)
            {
                long len = r.Count * cluster;
                while (got < n && off + got < pos + len)
                {
                    long inside = off + got - pos; int c = (int)Math.Min(n - got, len - inside);
                    if (r.Lcn >= 0) Array.Copy(R.Read(Start + r.Lcn * cluster + inside, c), 0, o, got, c);
                    got += c;
                }
                pos += len; if (got == n) return o;
            }
            throw new VolumeException("file is cut short");
        }
        byte[] Rec(long i) { try { return Fix(ReadRuns(mft, i * record, record)); } catch (VolumeException) { return null; } }

        List<KeyValuePair<int, Attr>> Attrs(byte[] r)
        {
            var l = new List<KeyValuePair<int, Attr>>(); int o = U16(r, 20);
            while (o + 24 <= r.Length)
            {
                uint type = U32(r, o); if (type == 0xFFFFFFFF) break;
                int len = (int)Math.Min(U32(r, o + 4), int.MaxValue / 2); Must(len >= 24 && o + len <= r.Length, "damaged file record");
                bool named = r[o + 9] != 0;
                var a = new Attr { Flags = U16(r, o + 12), Resident = r[o + 8] == 0 };
                if (a.Resident)
                {
                    int n = (int)U32(r, o + 16), vo = U16(r, o + 20); Must(n >= 0 && vo + (long)n <= len, "damaged file record");
                    a.Value = new byte[n]; Array.Copy(r, o + vo, a.Value, 0, n); a.Size = a.Valid = n;
                }
                else
                {
                    a.Vcn = I64(r, o + 16); if (a.Vcn == 0) { a.Size = I64(r, o + 48); a.Valid = I64(r, o + 56); }
                    a.Runs = new List<Run>(); int p = o + U16(r, o + 32); long lcn = 0;
                    while (p < o + len && r[p] != 0)
                    {
                        int ln = r[p] & 15, on = r[p] >> 4; p++; Must(ln > 0 && ln <= 8 && on <= 8 && p + ln + on <= o + len, "damaged file record");
                        long c = 0, d = 0; for (int i = ln - 1; i >= 0; i--) c = c << 8 | r[p + i]; p += ln;
                        if (on > 0) { d = (sbyte)r[p + on - 1]; for (int i = on - 2; i >= 0; i--) d = d << 8 | r[p + i]; p += on; lcn += d; Must(lcn >= 0 && lcn + c <= clusters, "damaged file record"); }
                        Must(c > 0, "damaged file record");
                        a.Runs.Add(new Run { Lcn = on > 0 ? lcn : -1, Count = c });
                    }
                }
                if (!(named && type == 0x80)) l.Add(new KeyValuePair<int, Attr>((int)type, a));
                o += len;
            }
            return l;
        }
        IEnumerable<byte[]> Bits()
        {
            var r = Rec(6); Must(r != null, "no space map"); var at = Attrs(r); Must(!at.Any(x => x.Key == 0x20), "space map is too scattered");
            var a = at.Where(x => x.Key == 0x80).Select(x => x.Value).FirstOrDefault(); Must(a != null, "no space map");
            if (a.Resident) { yield return a.Value; yield break; }
            for (long o = 0; o < a.Size; o += 1 << 20) yield return ReadRuns(a.Runs, o, (int)Math.Min(1 << 20, a.Size - o));
        }
        public override IEnumerable<Range> Used()
        {
            foreach (var r in FromBits(Bits(), clusters, Start, cluster)) yield return r;
            long end = Start + Length; yield return new Range(end - Math.Min(1 << 20, Length), end);     // spare boot sector
        }
        public override Entry Root { get { return new Entry { IsDir = true, Id = 5 }; } }

        void Scan()
        {
            if (tree != null) return;
            tree = new Dictionary<long, List<Entry>>(); data = new Dictionary<long, List<Attr>>();
            long n = mft.Sum(r => r.Count) * cluster / record;
            for (long i = 0; i < n; i++)
            {
                var r = Rec(i); if (r == null || (r[22] & 1) == 0) continue;
                long owner = I64(r, 32) & 0xFFFFFFFFFFFF; if (owner == 0) owner = i;
                List<KeyValuePair<int, Attr>> at; try { at = Attrs(r); } catch (VolumeException) { continue; }
                foreach (var a in at.Where(x => x.Key == 0x80)) { List<Attr> l; if (!data.TryGetValue(owner, out l)) data[owner] = l = new List<Attr>(); l.Add(a.Value); }
                if (i < 24 && i != 5) continue;                      // Windows' own hidden files
                foreach (var a in at.Where(x => x.Key == 0x30 && x.Value.Resident && x.Value.Value.Length >= 66))
                {
                    var v = a.Value.Value; if (v[65] == 2 || 66 + v[64] * 2 > v.Length) continue;      // skip short DOS names
                    long parent = I64(v, 0) & 0xFFFFFFFFFFFF; if (parent == owner) continue;
                    DateTime? t = null; try { t = DateTime.FromFileTimeUtc(I64(v, 16)).ToLocalTime(); } catch (ArgumentException) { }
                    List<Entry> l; if (!tree.TryGetValue(parent, out l)) tree[parent] = l = new List<Entry>();
                    l.Add(new Entry { Name = Encoding.Unicode.GetString(v, 66, v[64] * 2), IsDir = (U32(v, 56) & 0x10000000) != 0, Id = owner, Modified = t });
                }
            }
            foreach (var e in tree.Values.SelectMany(x => x)) { List<Attr> l; if (!e.IsDir && data.TryGetValue(e.Id, out l)) e.Size = l.Where(a => a.Vcn == 0).Select(a => a.Size).FirstOrDefault(); }
        }
        public override List<Entry> List(Entry dir) { Scan(); List<Entry> l; return tree.TryGetValue(dir.Id, out l) ? l : new List<Entry>(); }
        public override void Extract(Entry f, Stream to, CancellationToken cancel, Action<long> step)
        {
            Scan(); List<Attr> l; if (!data.TryGetValue(f.Id, out l)) return;
            var first = l.First(a => a.Vcn == 0);
            Must((first.Flags & 0x40FF) == 0, "it's compressed or encrypted by Windows, so it can't be pulled out here");
            if (first.Resident) { to.Write(first.Value, 0, first.Value.Length); step(first.Value.Length); return; }
            var runs = new List<Run>(); long vcn = 0;
            foreach (var a in l.OrderBy(x => x.Vcn)) { Must(a.Vcn == vcn, "file is cut short"); runs.AddRange(a.Runs); vcn += a.Runs.Sum(r => r.Count); }
            for (long o = 0; o < first.Size; )
            {
                cancel.ThrowIfCancellationRequested();
                int n = (int)Math.Min(1 << 20, first.Size - o); var b = o < first.Valid ? ReadRuns(runs, o, n) : new byte[n];
                if (o + n > first.Valid && o < first.Valid) Array.Clear(b, (int)(first.Valid - o), (int)(o + n - first.Valid));
                to.Write(b, 0, n); o += n; step(n);
            }
        }
    }
}
