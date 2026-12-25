// Makes and stretches file systems: FAT32 formatting at any size, and growing FAT32, exFAT and NTFS copies.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace StickTwin
{
    static class Put
    {
        public static void U16(byte[] b, int o, int v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); }
        public static void U32(byte[] b, int o, long v) { BitConverter.GetBytes((uint)v).CopyTo(b, o); }
        public static void I64(byte[] b, int o, long v) { BitConverter.GetBytes(v).CopyTo(b, o); }
        public static void Zeros(ITarget t, long at, long count)
        {
            var z = new byte[(int)Math.Min(Cloner.Chunk, Math.Max(count, 1))];
            while (count > 0) { int n = (int)Math.Min(z.Length, count); t.Write(at, z, 0, n); at += n; count -= n; }
        }
    }

    public static class Fat32Maker
    {
        public const long MinBytes = 34L << 20, MB = 1 << 20;

        /// <summary>One partition over the whole drive, starting at 1 MB. Returns its length.</summary>
        public static long PartitionLength(ITarget t) { return Math.Min((t.Capacity - 2 * MB) / MB * MB, 0xFFFFFFFFL / 2048 * 2048 * t.SectorSize); }

        public static void WriteTable(ITarget t, byte type)
        {
            int ss = t.SectorSize; long len = PartitionLength(t);
            var m = new byte[ss]; var id = Guid.NewGuid().ToByteArray(); Array.Copy(id, 0, m, 440, 4);
            int o = 446; m[o] = 0x80; m[o + 1] = 0xFE; m[o + 2] = 0xFF; m[o + 3] = 0xFF; m[o + 4] = type; m[o + 5] = 0xFE; m[o + 6] = 0xFF; m[o + 7] = 0xFF;
            Put.U32(m, o + 8, MB / ss); Put.U32(m, o + 12, len / ss); m[510] = 0x55; m[511] = 0xAA;
            t.Write(0, m, 0, ss);
        }

        public static void Format(ITarget t, string label)
        {
            int bps = t.SectorSize; long len = PartitionLength(t), start = MB, total = len / bps;
            if (len < MinBytes * (bps / 512)) throw new CloneException("This drive is too small for FAT32.");
            long cl = len <= 260 * MB ? 512 : len <= 8L << 30 ? 4096 : len <= 16L << 30 ? 8192 : len <= 32L << 30 ? 16384 : len <= 2L << 40 ? 32768 : 65536;
            int spc = (int)Math.Max(1, cl / bps); long fat = 1, rsv = 32;
            for (int i = 0; i < 50; i++)
            {
                rsv = 32; long per = MB / bps; rsv += (per - (rsv + 2 * fat) % per) % per;       // line the files up with the flash
                long c = (total - rsv - 2 * fat) / spc, need = ((c + 2) * 4 + bps - 1) / bps; if (need <= fat) break; fat = need;
            }
            long clusters = (total - rsv - 2 * fat) / spc;
            if (clusters < 65525) throw new CloneException("This drive is too small for FAT32.");
            var b = new byte[bps * 12]; b[0] = 0xEB; b[1] = 0x58; b[2] = 0x90; Encoding.ASCII.GetBytes("MSDOS5.0").CopyTo(b, 3);
            Put.U16(b, 11, bps); b[13] = (byte)spc; Put.U16(b, 14, (int)rsv); b[16] = 2; b[21] = 0xF8; Put.U16(b, 24, 63); Put.U16(b, 26, 255);
            Put.U32(b, 28, start / bps); Put.U32(b, 32, total); Put.U32(b, 36, fat); Put.U32(b, 44, 2); Put.U16(b, 48, 1); Put.U16(b, 50, 6);
            b[64] = 0x80; b[66] = 0x29; Array.Copy(Guid.NewGuid().ToByteArray(), 0, b, 67, 4);
            string name = Label(label).ToUpperInvariant(); Encoding.ASCII.GetBytes((name == "" ? "NO NAME" : name).PadRight(11)).CopyTo(b, 71); Encoding.ASCII.GetBytes("FAT32   ").CopyTo(b, 82);
            b[90] = 0xEB; b[91] = 0xFE; b[510] = 0x55; b[511] = 0xAA;
            int f = bps; Put.U32(b, f, 0x41615252); Put.U32(b, f + 484, 0x61417272); Put.U32(b, f + 488, clusters - 1); Put.U32(b, f + 492, 3); b[f + 510] = 0x55; b[f + 511] = 0xAA;
            b[2 * bps + 510] = 0x55; b[2 * bps + 511] = 0xAA;
            Array.Copy(b, 0, b, 6 * bps, 3 * bps);
            Put.Zeros(t, start, (rsv + 2 * fat) * bps + Math.Max(cl, bps * spc));
            var e = new byte[bps]; Put.U32(e, 0, 0x0FFFFFF8); Put.U32(e, 4, 0x0FFFFFFF); Put.U32(e, 8, 0x0FFFFFFF);
            t.Write(start + rsv * bps, e, 0, bps); t.Write(start + (rsv + fat) * bps, e, 0, bps);
            if (name != "") { var d = new byte[bps]; Encoding.ASCII.GetBytes(name.PadRight(11)).CopyTo(d, 0); d[11] = 8; Put.U16(d, 24, 0x21); t.Write(start + (rsv + 2 * fat) * bps, d, 0, bps); }
            t.Write(start, b, 0, b.Length);
        }

        public static string Label(string s)
        {
            var ok = new string((s ?? "").Where(c => c < 128 && (char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_')).ToArray()).Trim();
            return ok.Substring(0, Math.Min(11, ok.Length)).Trim();
        }
    }

    /// <summary>How to stretch the last partition of a copy over a bigger drive.</summary>
    public class GrowPlan
    {
        public int Slot; public long PartStart, NewEnd, ShiftFrom, ShiftBy; public string Kind;
        Volume vol; long newFat, newClusters; int ss;
        const long MB = 1 << 20;

        public static GrowPlan Make(SourceInfo info, int ss, ITarget dst, out string note)
        {
            note = null;
            var lay = info.Layout; long cap = dst.Capacity;
            if (lay.IsIso || lay.Parts.Count == 0 || lay.Parts[0].Slot < 0) { note = "Its layout can't be stretched, so the extra space was left unused."; return null; }
            var p = lay.Parts.OrderBy(q => q.Start).Last();
            long end = lay.IsGpt ? cap - (Gpt.EntrySectors(info.Head, ss) + 1L) * ss : cap;
            end = p.Start + (end - p.Start) / MB * MB;
            if (!lay.IsGpt) end = Math.Min(end, p.Start + 0xFFFFFFFFL / 2048 * 2048 * ss);
            if (end < p.Start + p.Length + 16 * MB) return null;                     // no extra space worth having
            Volume v = null;
            try { if (!p.Extended) v = Volume.Open(info.Reader, p.Start, p.Length, true); } catch (VolumeException) { }
            if (v == null || v.Kind == "FAT16") { note = "Its last partition can't be stretched, so the extra space was left unused."; return null; }
            var g = new GrowPlan { Slot = p.Slot, PartStart = p.Start, NewEnd = end, Kind = v.Kind, vol = v, ss = ss };
            long bytes = end - p.Start;
            var f = v as Fat; var x = v as ExFat;
            if (f != null)
            {
                long tot = bytes / f.Sector, step = MB / f.Sector / f.Copies, add = -step; long spc = f.Cluster / f.Sector;
                if (tot > 0xFFFFFFFFL) tot = 0xFFFFFFFFL;
                do { add += step; g.newFat = f.FatSectors + add; g.newClusters = (tot - f.Reserved - f.Copies * g.newFat) / spc; } while ((g.newClusters + 2) * 4 > g.newFat * f.Sector);
                if (g.newClusters > 0x0FFFFFF0) { note = "FAT32 can't fill a drive this big, so the extra space was left unused."; return null; }
                g.ShiftFrom = f.Heap; g.ShiftBy = add * f.Copies * f.Sector;
            }
            else if (x != null)
            {
                long add = -MB, heap;
                do { add += MB; heap = x.Heap + add; g.newClusters = (end - heap) / x.Cluster; } while ((g.newClusters + 2) * 4 > heap - x.FatAt);
                if (g.newClusters > 0xFFFFFFF0L || (g.newClusters + 7) / 8 > 512 * MB) { note = "The extra space was left unused."; return null; }
                g.newFat = (heap - x.FatAt) / x.Sector; g.ShiftFrom = x.Heap; g.ShiftBy = add;
                if (g.newClusters - x.Clusters <= ((g.newClusters + 7) / 8 + x.Cluster - 1) / x.Cluster) return null;
            }
            if (g.ShiftFrom < MB && g.ShiftBy > 0) { note = "Its layout can't be stretched, so the extra space was left unused."; return null; }
            return g;
        }

        public void PatchMbr(byte[] first, int ss) { Put.U32(first, 446 + 16 * Slot + 12, (NewEnd - PartStart) / ss); }

        /// <summary>The files are in place. Now make the file system itself bigger. NTFS is finished by Windows afterwards.</summary>
        public void Finish(ITarget t)
        {
            if (vol is Fat) FinishFat(t, (Fat)vol); else if (vol is ExFat) FinishExFat(t, (ExFat)vol);
        }

        void FinishFat(ITarget t, Fat f)
        {
            using (var back = t.OpenForVerify(t.Capacity))
            {
                var r = new DiskReader(back); long keep = (f.Clusters + 2) * 4, second = f.FatAt + newFat * f.Sector;
                for (long o = 0; o < newFat * f.Sector; )
                {
                    int n = (int)Math.Min(Cloner.Chunk, newFat * f.Sector - o); var b = new byte[n];
                    if (o < keep) { int c = (int)Math.Min(n, keep - o); Array.Copy(r.Read(f.FatAt + o, c), b, c); }
                    if (f.Copies == 2) t.Write(second + o, b, 0, n);
                    if (o + n > keep) { t.Write(f.FatAt + o, b, 0, n); r = new DiskReader(back); }
                    o += n;
                }
                foreach (int at in new[] { 0, (int)BitConverter.ToUInt16(r.Read(PartStart, 512), 50) })
                {
                    if (at != 0 && at >= f.Reserved - 1) continue;
                    long o = PartStart + (long)at * f.Sector; var b = r.Read(o, f.Sector);
                    if (b[510] != 0x55) continue;
                    Put.U16(b, 19, 0); Put.U32(b, 32, Math.Min((NewEnd - PartStart) / f.Sector, 0xFFFFFFFFL)); Put.U32(b, 36, newFat); t.Write(o, b, 0, b.Length);
                    int fi = BitConverter.ToUInt16(b, 48); if (fi == 0 || fi == 0xFFFF || at + fi >= f.Reserved) continue;
                    o += (long)fi * f.Sector; b = r.Read(o, f.Sector);
                    if (BitConverter.ToUInt32(b, 484) == 0x61417272) { Put.U32(b, 488, 0xFFFFFFFF); Put.U32(b, 492, 0xFFFFFFFF); t.Write(o, b, 0, b.Length); }
                }
            }
        }

        void FinishExFat(ITarget t, ExFat x)
        {
            using (var back = t.OpenForVerify(t.Capacity))
            {
                var r = new DiskReader(back); long heap = x.Heap + ShiftBy; x.MoveTo(r, heap); long keep = (x.Clusters + 2) * 4, size = newFat * x.Sector;
                Func<long, long> at = c => heap + (c - 2) * x.Cluster;
                // A bigger space map, placed at the start of the new space.
                long bytes = (newClusters + 7) / 8, first = x.Clusters + 2; int need = (int)((bytes + x.Cluster - 1) / x.Cluster);
                var bits = new byte[(long)need * x.Cluster]; long c0 = x.BitmapCluster, pos = 0; var old = new List<long>();
                for (long left = (x.Clusters + 7) / 8; left > 0; left -= x.Cluster)
                {
                    old.Add(c0); Array.Copy(r.Read(at(c0), x.Cluster), 0, bits, pos, Math.Min(left, x.Cluster)); pos += x.Cluster;
                    c0 = BitConverter.ToUInt32(r.Read(x.FatAt + c0 * 4, 4), 0);
                }
                for (long i = x.Clusters; i < (x.Clusters + 7) / 8 * 8; i++) bits[i / 8] &= (byte)~(1 << (int)(i % 8));
                Action<long, bool> set = (c, on) => { long i = c - 2; if (on) bits[i / 8] |= (byte)(1 << (int)(i % 8)); else bits[i / 8] &= (byte)~(1 << (int)(i % 8)); };
                foreach (var c in old) set(c, false);
                for (int i = 0; i < need; i++) set(first + i, true);
                for (long o = 0; o < bits.Length; o += Cloner.Chunk) { int n = (int)Math.Min(Cloner.Chunk, bits.Length - o); var b = new byte[n]; Array.Copy(bits, o, b, 0, n); t.Write(at(first) + o, b, 0, n); }

                for (long o = 0; o < size; )
                {
                    int n = (int)Math.Min(Cloner.Chunk, size - o); var b = new byte[n]; bool changed = o + n > keep;
                    if (o < keep) { int c = (int)Math.Min(n, keep - o); Array.Copy(r.Read(x.FatAt + o, c), b, c); }
                    Action<long, long> link = (c, v) => { long i = c * 4 - o; if (i >= 0 && i < n) { Put.U32(b, (int)i, v); changed = true; } };
                    foreach (var c in old) link(c, 0);
                    for (int i = 0; i < need; i++) link(first + i, i == need - 1 ? 0xFFFFFFFF : first + i + 1);
                    if (changed) t.Write(x.FatAt + o, b, 0, n);
                    o += n;
                }
                long e = x.BitmapEntryAt, sec = e / x.Sector * x.Sector; r = new DiskReader(back);
                var d = r.Read(sec, x.Sector); Put.U32(d, (int)(e - sec) + 20, first); Put.I64(d, (int)(e - sec) + 24, bytes); t.Write(sec, d, 0, d.Length);

                var boot = r.Read(PartStart, x.Sector * 12);
                Put.I64(boot, 72, (NewEnd - PartStart) / x.Sector); Put.U32(boot, 84, newFat); Put.U32(boot, 88, (heap - PartStart) / x.Sector); Put.U32(boot, 92, newClusters); boot[112] = 0xFF;
                uint sum = 0; for (int i = 0; i < x.Sector * 11; i++) if (i != 106 && i != 107 && i != 112) sum = ((sum & 1) != 0 ? 0x80000000u : 0) + (sum >> 1) + boot[i];
                for (int i = 0; i < x.Sector; i += 4) Put.U32(boot, x.Sector * 11 + i, sum);
                t.Write(PartStart + 12 * x.Sector, boot, 0, boot.Length); t.Write(PartStart, boot, 0, boot.Length);
            }
        }
    }
}
