// Finds deleted files: first from what the file system still remembers, then by spotting files by their content in empty space.
// Only ever reads from the drive being searched.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace StickTwin
{
    public enum Health { Good, Maybe, Poor }

    public class Lost
    {
        public string Name = "", Folder = ""; public long Size; public DateTime? Modified; public Health State; public bool Tick, ByContent;
        internal List<Range> Pieces; internal byte[] Inline; internal Action<Stream, CancellationToken> Copy;      // a piece that starts at -1 is a gap of zeros
        public string Ext { get { int i = Name.LastIndexOf('.'); return i < 0 ? "" : Name.Substring(i + 1).ToLowerInvariant(); } }
        static readonly string[] photo = "jpg jpeg png heic heif gif bmp tif tiff webp avif cr2 cr3 nef arw dng raf orf rw2".Split(new[] { ' ' }), video = "mp4 mov m4v avi mkv webm mts m2ts ts mpg mpeg wmv 3gp flv insv lrv".Split(new[] { ' ' }), doc = "pdf doc docx xls xlsx ppt pptx odt ods odp rtf txt csv md epub pages numbers key".Split(new[] { ' ' }), music = "mp3 wav flac m4a aac ogg opus wma aiff".Split(new[] { ' ' });
        /// <summary>0 photo, 1 video, 2 document, 3 music, 4 anything else.</summary>
        public int Kind { get { string e = Ext; return photo.Contains(e) ? 0 : video.Contains(e) ? 1 : doc.Contains(e) ? 2 : music.Contains(e) ? 3 : 4; } }
    }

    /// <summary>The empty space of a disk, which can also be read as if it were one long file with the used parts cut out.</summary>
    public class FreeSpace
    {
        readonly List<Range> list = new List<Range>(); readonly List<long> at = new List<long>(); public long Bytes { get; private set; }
        public FreeSpace(IEnumerable<Range> used, long start, long end)
        {
            long p = start; foreach (var u in used.OrderBy(x => x.Start)) { if (u.Start > p) Add(p, Math.Min(u.Start, end)); p = Math.Max(p, u.End); if (p >= end) break; }
            if (p < end) Add(p, end);
        }
        void Add(long a, long b) { if (b <= a) return; at.Add(Bytes); list.Add(new Range(a, b)); Bytes += b - a; }
        int Find(long pos) { int lo = 0, hi = list.Count; while (lo < hi) { int m = (lo + hi) / 2; if (list[m].End <= pos) lo = m + 1; else hi = m; } return lo; }
        int FindAt(long o) { int i = at.BinarySearch(o); return i >= 0 ? i : ~i - 1; }
        public bool IsFree(long a, long b) { int i = Find(a); return i < list.Count && list[i].Start <= a && list[i].End >= b; }
        /// <summary>Where a disk position sits in the one-long-file view, or -1 when it's in use.</summary>
        public long Where(long pos) { int i = Find(pos); return i < list.Count && list[i].Start <= pos ? at[i] + pos - list[i].Start : -1; }
        public long Disk(long o) { int i = FindAt(o); return list[i].Start + o - at[i]; }
        public List<Range> Pieces(long o, long n)
        {
            var l = new List<Range>(); if (n <= 0) return l;
            for (int i = FindAt(o); i < list.Count && n > 0; i++) { long a = list[i].Start + o - at[i], c = Math.Min(n, list[i].End - a); l.Add(new Range(a, a + c)); n -= c; o += c; }
            return l;
        }
        public byte[] Read(DiskReader r, long o, int n)
        {
            n = (int)Math.Max(0, Math.Min(n, Bytes - o)); var b = new byte[n]; int got = 0; foreach (var p in Pieces(o, n)) { int c = (int)(p.End - p.Start); Array.Copy(r.Read(p.Start, c), 0, b, got, c); got += c; } return b;
        }
    }

    public abstract partial class Volume
    {
        /// <summary>Deleted files this file system still has a note of.</summary>
        public abstract IEnumerable<Lost> Deleted(FreeSpace free, CancellationToken cancel);

        /// <summary>Files Windows moved to the Recycle Bin. They're all still there.</summary>
        public IEnumerable<Lost> Binned(CancellationToken cancel)
        {
            var l = new List<Lost>();
            foreach (var bin in List(Root).Where(e => e.IsDir && (e.Name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) || e.Name.Equals("RECYCLER", StringComparison.OrdinalIgnoreCase))))
                foreach (var who in List(bin).Where(e => e.IsDir))
                {
                    var inside = List(who);
                    foreach (var e in inside.Where(x => x.Name.StartsWith("$R", StringComparison.OrdinalIgnoreCase)))
                    {
                        cancel.ThrowIfCancellationRequested(); string name = null, from = "Recycle Bin"; var note = inside.FirstOrDefault(x => x.Name.Equals("$I" + e.Name.Substring(2), StringComparison.OrdinalIgnoreCase) && !x.IsDir && x.Size < 4096);
                        if (note != null) try { var m = new MemoryStream(); Extract(note, m, cancel, x => { }); var b = m.ToArray(); int o = b.Length > 8 && b[0] == 2 ? 28 : 24; if (b.Length > o) name = Encoding.Unicode.GetString(b, o, b.Length - o).Split(new[] { '\0' })[0]; } catch (VolumeException) { }
                        if (!string.IsNullOrEmpty(name)) { int i = name.LastIndexOf('\\'); if (i > 2) from += "\\" + name.Substring(3, i - 3); name = name.Substring(i + 1); } else name = e.Name;
                        if (e.IsDir) Under(e, from + "\\" + name, l, 0, cancel); else l.Add(Kept(e, name, from));
                    }
                }
            return l;
        }
        Lost Kept(Entry e, string name, string folder) { return new Lost { Name = name, Folder = folder, Size = e.Size, Modified = e.Modified, State = Health.Good, Copy = (s, c) => Extract(e, s, c, x => { }) }; }
        void Under(Entry dir, string path, List<Lost> l, int depth, CancellationToken cancel) { if (depth > 40) return; foreach (var e in List(dir)) { cancel.ThrowIfCancellationRequested(); if (e.IsDir) Under(e, path + "\\" + e.Name, l, depth + 1, cancel); else l.Add(Kept(e, e.Name, path)); } }
    }

    public abstract partial class ChainVolume
    {
        protected class Note { public string Name; public bool Gone, IsDir, Contiguous; public long Size, Cluster; public DateTime? Modified; }
        /// <summary>Every entry in a folder's raw bytes, deleted ones too. Stops at the folder's end mark.</summary>
        protected abstract List<Note> Notes(byte[] dir, out bool ended);
        /// <summary>A chance for a file system to work out a first cluster that was partly wiped. Null when it can't be found.</summary>
        protected virtual long? Mend(Note n, long parent, FreeSpace free) { return n.Cluster; }
        protected abstract byte[] RootBytes();
        protected bool Valid(long c) { return c >= 2 && c < Clusters + 2; }

        public override IEnumerable<Lost> Deleted(FreeSpace free, CancellationToken cancel)
        {
            var seen = new HashSet<long>(); var todo = new Stack<KeyValuePair<Note, string>>(); todo.Push(new KeyValuePair<Note, string>(null, ""));
            while (todo.Count > 0)
            {
                cancel.ThrowIfCancellationRequested(); var at = todo.Pop(); var dir = at.Key; byte[] raw; bool ended;
                if (dir == null) raw = RootBytes();
                else
                {
                    if (!Valid(dir.Cluster) || !seen.Add(dir.Cluster)) continue;
                    if (!dir.Gone) { try { raw = ReadChain(dir.Cluster, dir.Contiguous, dir.Size > 0 ? dir.Size : -1, 256 << 20); } catch (VolumeException) { continue; } }
                    else
                    {
                        // The folder's own space may have been used again. Only go on while it still looks like a folder.
                        var m = new MemoryStream(); for (long c = dir.Cluster; Valid(c) && m.Length < 16 << 20 && free.IsFree(At(c), At(c) + Cluster); c++) { var b = R.Read(At(c), Cluster); if (!LooksLikeFolder(b, c == dir.Cluster, dir.Cluster)) break; m.Write(b, 0, b.Length); Notes(b, out ended); if (ended) break; }
                        raw = m.ToArray();
                    }
                }
                foreach (var n in Notes(raw, out ended))
                {
                    bool gone = n.Gone || dir != null && dir.Gone; if (!gone && !n.IsDir) continue; n.Gone = gone; string path = at.Value + (at.Value == "" ? "" : "\\") + n.Name;
                    long? first = gone ? Mend(n, dir == null ? 0 : dir.Cluster, free) : n.Cluster; if (first.HasValue) n.Cluster = first.Value;
                    if (n.IsDir) { if (first.HasValue && at.Value.Length < 2000) todo.Push(new KeyValuePair<Note, string>(n, path)); continue; }
                    if (n.Size <= 0) continue; var f = new Lost { Name = n.Name, Folder = at.Value, Size = n.Size, Modified = n.Modified, State = Health.Poor };
                    if (first.HasValue && Valid(n.Cluster)) Trace(n, f, free); if (f.Pieces != null) yield return f;
                }
            }
        }
        protected abstract bool LooksLikeFolder(byte[] b, bool first, long cluster);
        protected virtual void Trace(Note n, Lost f, FreeSpace free)
        {
            long a = At(n.Cluster), need = (n.Size + Cluster - 1) / Cluster * Cluster; if (a + need > Heap + Clusters * Cluster) return;
            f.Pieces = new List<Range> { new Range(a, a + n.Size) };
            if (free.IsFree(a, a + need)) { f.State = Health.Good; return; }
            long o = free.Where(a); if (o >= 0 && o + need <= free.Bytes) { f.Pieces = free.Pieces(o, n.Size); f.State = Health.Maybe; }      // step over space that's in use now
        }
    }

    public partial class Fat
    {
        protected override byte[] RootBytes() { return EntrySize == 4 ? ReadChain(RootCluster, false, -1, 64 << 20) : R.Read(rootAt, rootEntries * 32); }
        protected override bool LooksLikeFolder(byte[] b, bool first, long cluster)
        {
            if (first) return b[0] == '.' && b[1] == ' ' && (b[11] & 16) != 0 && b[32] == '.' && b[33] == '.';
            for (int o = 0; o + 32 <= Math.Min(b.Length, 2048); o += 32) { if (b[o] == 0) return o > 0; if (b[o + 11] == 0x0F) continue; if ((b[o + 11] & 0xC0) != 0 || b[o + 1] < 32) return false; } return true;
        }
        protected override List<Note> Notes(byte[] d, out bool ended)
        {
            var l = new List<Note>(); var lfn = new List<string>(); int sum = -1; ended = false;
            for (int o = 0; o + 32 <= d.Length; o += 32)
            {
                if (d[o] == 0) { ended = true; break; } int attr = d[o + 11];
                if ((attr & 0x3F) == 0x0F)
                {
                    if (d[o + 13] != sum || d[o] != 0xE5 && (d[o] & 0x40) != 0) { lfn.Clear(); sum = d[o + 13]; }
                    lfn.Insert(0, Encoding.Unicode.GetString(d, o + 1, 10) + Encoding.Unicode.GetString(d, o + 14, 12) + Encoding.Unicode.GetString(d, o + 28, 4)); continue;
                }
                if ((attr & 8) != 0 || (attr & 0xC0) != 0 || d[o] == '.') { lfn.Clear(); sum = -1; continue; }
                bool gone = d[o] == 0xE5; string name = string.Concat(lfn.ToArray()); int z = name.IndexOf('\0'); if (z >= 0) name = name.Substring(0, z);
                if (name != "")
                {
                    // The short name's first letter is wiped on deletion, so try every letter against the check number the long name carries.
                    bool fits = false; for (int c = gone ? 1 : d[o]; c <= (gone ? 255 : d[o]) && !fits; c++) { int cs = c; for (int i = 1; i < 11; i++) cs = ((cs >> 1) | ((cs & 1) << 7)) + d[o + i] & 0xFF; fits = cs == sum; } if (!fits) name = "";
                }
                if (name == "")
                {
                    var cp = Encoding.GetEncoding(437); string n = (gone ? "_" : cp.GetString(d, o, 1)) + cp.GetString(d, o + 1, 7).TrimEnd(new[] { ' ' }), x = cp.GetString(d, o + 8, 3).TrimEnd(new[] { ' ' });
                    if ((d[o + 12] & 8) != 0) n = n.ToLowerInvariant(); if ((d[o + 12] & 16) != 0) x = x.ToLowerInvariant(); name = x == "" ? n : n + "." + x;
                }
                lfn.Clear(); sum = -1;
                l.Add(new Note { Name = name, Gone = gone, IsDir = (attr & 16) != 0, Size = (attr & 16) != 0 ? 0 : U32(d, o + 28), Modified = Dos(U16(d, o + 24), U16(d, o + 22)), Cluster = U16(d, o + 26) | (EntrySize == 4 ? (long)U16(d, o + 20) << 16 : 0) });
            }
            return l;
        }
        /// <summary>On FAT32, Windows wipes the top half of a deleted file's position. The bottom half leaves a few candidates, and the file's first bytes show which one it is.</summary>
        protected override long? Mend(Note n, long parent, FreeSpace free)
        {
            if (EntrySize == 2 || n.Cluster > 0xFFFF || Clusters < 0x10000) return n.Cluster; if (n.Cluster == 0) return null;
            var tries = new List<long> { parent >> 16 }; for (long h = 0; h <= Clusters >> 16 && h < 4096; h++) if (h != parent >> 16) tries.Add(h);
            long? some = null; bool known = n.IsDir || Sniff.Knows(n.Name);
            foreach (var h in tries)
            {
                long c = h << 16 | n.Cluster; if (!Valid(c) || !free.IsFree(At(c), At(c) + Cluster)) continue; if (!known) return c; some = some ?? c;
                var b = R.Read(At(c), Math.Min(Cluster, 4096)); if (n.IsDir ? b[0] == '.' && b[32] == '.' && U16(b, 26) == (c & 0xFFFF) && U16(b, 20) == c >> 16 : Sniff.Fits(n.Name, b) == true) return c;
            }
            return n.IsDir ? null : some;
        }
    }

    public partial class ExFat
    {
        protected override byte[] RootBytes() { return ReadChain(RootCluster, false, -1, 256 << 20); }
        protected override bool LooksLikeFolder(byte[] b, bool first, long cluster) { int t = b[0] & 0x7F; return first ? t == 5 : t == 5 || t == 0x40 || t == 0x41 || b[0] == 0; }
        protected override List<Note> Notes(byte[] d, out bool ended)
        {
            var l = new List<Note>(); ended = false;
            for (int o = 0; o + 32 <= d.Length; o += 32)
            {
                if (d[o] == 0) { ended = true; break; } if ((d[o] & 0x7F) != 5) continue;
                int more = d[o + 1]; if (more < 2 || more > 18 || o + 32 * (more + 1) > d.Length || (d[o + 32] & 0x7F) != 0x40) continue;
                int s = o + 32, len = d[s + 3]; var name = new StringBuilder(); for (int i = 2; i <= more; i++) if ((d[o + 32 * i] & 0x7F) == 0x41) name.Append(Encoding.Unicode.GetString(d, o + 32 * i + 2, 30));
                if (len == 0 || name.Length < len) continue; uint t = U32(d, o + 12); bool isDir = (U16(d, o + 4) & 16) != 0;
                l.Add(new Note { Name = name.ToString().Substring(0, len), Gone = d[o] == 5, IsDir = isDir, Size = I64(d, s + 24), Cluster = U32(d, s + 20), Contiguous = (d[s + 1] & 2) != 0, Modified = Dos((int)(t >> 16), (int)(t & 0xFFFF)) }); o += 32 * more;
            }
            return l;
        }
        protected override void Trace(Note n, Lost f, FreeSpace free)
        {
            if (!n.Contiguous)
                try
                {
                    // exFAT leaves the table of a scattered file in place, so its pieces can often still be followed.
                    var l = new List<Range>(); long left = n.Size; bool good = true;
                    foreach (var c in Chain(n.Cluster, false, n.Size)) { long a = At(c), k = Math.Min(left, Cluster); if (!free.IsFree(a, a + Cluster)) good = false; if (l.Count > 0 && l[l.Count - 1].End == a) l[l.Count - 1] = new Range(l[l.Count - 1].Start, a + k); else l.Add(new Range(a, a + k)); left -= k; }
                    if (left <= 0) { f.Pieces = l; f.State = good ? Health.Good : Health.Poor; return; }
                }
                catch (VolumeException) { }
            base.Trace(n, f, free);
        }
    }

    public partial class Ntfs
    {
        public override IEnumerable<Lost> Deleted(FreeSpace free, CancellationToken cancel)
        {
            var names = new Dictionary<long, KeyValuePair<long, string>>(); var found = new List<KeyValuePair<long, Lost>>(); long n = mft.Sum(r => r.Count) * cluster / record;
            for (long i = 0; i < n; i++)
            {
                if ((i & 255) == 0) cancel.ThrowIfCancellationRequested(); var r = Rec(i); if (r == null || i < 24 && i != 5) continue; bool live = (r[22] & 1) != 0, dir = (r[22] & 2) != 0; if (live && !dir || (I64(r, 32) & 0xFFFFFFFFFFFF) != 0) continue;
                List<KeyValuePair<int, Attr>> at; try { at = Attrs(r); } catch (VolumeException) { continue; }
                byte[] v = at.Where(x => x.Key == 0x30 && x.Value.Resident && x.Value.Value.Length >= 66 && 66 + x.Value.Value[64] * 2 <= x.Value.Value.Length).Select(x => x.Value.Value).OrderBy(x => x[65] == 2).FirstOrDefault(); if (v == null) continue;
                string name = Encoding.Unicode.GetString(v, 66, v[64] * 2); long parent = I64(v, 0) & 0xFFFFFFFFFFFF; if (dir) { names[i] = new KeyValuePair<long, string>(parent, name); continue; }
                var a = at.Where(x => x.Key == 0x80).Select(x => x.Value).OrderBy(x => x.Vcn).ToList(); if (a.Count == 0 || a[0].Vcn != 0 || a[0].Size <= 0 || (a[0].Flags & 0x40FF) != 0) continue;
                var f = new Lost { Name = name, Size = a[0].Size }; try { f.Modified = DateTime.FromFileTimeUtc(I64(v, 16)).ToLocalTime(); } catch (ArgumentException) { }
                if (a[0].Resident) f.Inline = a[0].Value;
                else
                {
                    f.Pieces = new List<Range>(); long left = f.Size, used = 0;
                    foreach (var run in a.SelectMany(x => x.Runs)) { long c = Math.Min(left, run.Count * cluster); if (c <= 0) break; long s = Start + run.Lcn * cluster; f.Pieces.Add(run.Lcn < 0 ? new Range(-1, c - 1) : new Range(s, s + c)); if (run.Lcn >= 0 && !free.IsFree(s, s + run.Count * cluster)) used++; left -= c; }
                    f.State = left > 0 || used > 0 ? Health.Poor : Health.Good;
                }
                found.Add(new KeyValuePair<long, Lost>(parent, f));
            }
            foreach (var x in found)
            {
                var path = new List<string>(); long p = x.Key; for (int k = 0; k < 60 && p != 5; k++) { KeyValuePair<long, string> d; if (!names.TryGetValue(p, out d)) { path.Add("Unknown folder"); break; } path.Add(d.Value); p = d.Key; }
                path.Reverse(); x.Value.Folder = string.Join("\\", path.ToArray()); yield return x.Value;
            }
        }
    }

    /// <summary>Recognises files by their first bytes.</summary>
    public static class Sniff
    {
        static bool Is(byte[] b, int o, string s) { if (b.Length < o + s.Length) return false; for (int i = 0; i < s.Length; i++) if (b[o + i] != s[i]) return false; return true; }
        static string Group(string name)
        {
            switch (new Lost { Name = name }.Ext)
            {
                case "jpg": case "jpeg": return "jpg"; case "png": return "png"; case "gif": return "gif"; case "pdf": return "pdf"; case "bmp": return "bmp"; case "7z": return "7z"; case "rar": return "rar";
                case "docx": case "xlsx": case "pptx": case "zip": case "odt": case "ods": case "odp": case "epub": case "apk": case "jar": return "zip"; case "doc": case "xls": case "ppt": case "msi": return "ole";
                case "mp4": case "mov": case "m4v": case "m4a": case "3gp": case "heic": case "heif": case "cr3": case "insv": case "lrv": return "box"; case "avi": case "wav": case "webp": return "riff"; case "mkv": case "webm": return "mkv"; case "tif": case "tiff": case "nef": case "arw": case "dng": case "cr2": return "tif"; case "exe": case "dll": return "exe";
            }
            return null;
        }
        public static bool Knows(string name) { return Group(name) != null; }
        /// <summary>Null when this kind of file has no fixed start to compare with.</summary>
        public static bool? Fits(string name, byte[] b)
        {
            switch (Group(name))
            {
                case "jpg": return Is(b, 0, "\xFF\xD8\xFF"); case "png": return Is(b, 0, "\x89PNG"); case "gif": return Is(b, 0, "GIF8"); case "bmp": return Is(b, 0, "BM"); case "7z": return Is(b, 0, "7z\xBC\xAF"); case "rar": return Is(b, 0, "Rar!"); case "exe": return Is(b, 0, "MZ");
                case "pdf": for (int i = 0; i < Math.Min(1024, b.Length - 4); i++) if (Is(b, i, "%PDF")) return true; return false;
                case "zip": return Is(b, 0, "PK"); case "ole": return Is(b, 0, "\xD0\xCF\x11\xE0"); case "riff": return Is(b, 0, "RIFF"); case "mkv": return Is(b, 0, "\x1A\x45\xDF\xA3"); case "tif": return Is(b, 0, "II") || Is(b, 0, "MM");
                case "box": return new[] { "ftyp", "moov", "mdat", "free", "wide", "skip", "pnot" }.Any(x => Is(b, 4, x));
            }
            return null;
        }
        public static bool Start(byte[] b, int o)
        {
            switch (b[o])
            {
                case 0xFF: return b[o + 1] == 0xD8 && b[o + 2] == 0xFF && b[o + 3] >= 0xC0 && b[o + 3] != 0xFF; case 0x89: return Is(b, o, "\x89PNG\r\n\x1A\n"); case (byte)'%': return Is(b, o, "%PDF-"); case (byte)'P': return Is(b, o, "PK\x03\x04"); case 0xD0: return Is(b, o, "\xD0\xCF\x11\xE0\xA1\xB1\x1A\xE1"); case (byte)'R': return Is(b, o, "RIFF"); case (byte)'7': return Is(b, o, "7z\xBC\xAF\x27\x1C");
                case 0: return Is(b, o + 4, "ftyp") && b[o + 1] == 0;
            }
            return false;
        }
    }

    /// <summary>Works out where a file found by its first bytes ends, by reading it the way a program would.</summary>
    class Carver
    {
        readonly FreeSpace free; readonly DiskReader r; readonly CancellationToken cancel; byte[] page; long pageAt = -1; long nextZip = -1, zipFrom = -1, nextPdf = -1, pdfFrom = -1;
        public Carver(FreeSpace f, DiskReader d, CancellationToken c) { free = f; r = d; cancel = c; }
        int B(long o) { if (o < 0 || o >= free.Bytes) return -1; long p = o >> 18; if (p != pageAt) { cancel.ThrowIfCancellationRequested(); pageAt = -1; page = free.Read(r, p << 18, 1 << 18); pageAt = p; } return page[(int)(o & 0x3FFFF)]; }
        long Be(long o, int n) { long v = 0; for (int i = 0; i < n; i++) { int b = B(o + i); if (b < 0) return -1; v = v << 8 | (uint)b; } return v; }
        long Le(long o, int n) { long v = 0; for (int i = n - 1; i >= 0; i--) { int b = B(o + i); if (b < 0) return -1; v = v << 8 | (uint)b; } return v; }
        string S(long o, int n) { var s = new StringBuilder(); for (int i = 0; i < n; i++) { int b = B(o + i); s.Append(b < 0 ? '\0' : (char)b); } return s.ToString(); }
        long Seek(string what, long from, long limit)
        {
            long end = Math.Min(free.Bytes - what.Length, from + limit);
            for (long o = from; o <= end; o++)
            {
                if (B(o) < 0) return -1; int i = (int)(o & 0x3FFFF), stop = (int)Math.Min(page.Length, i + end - o + 1); i = Array.IndexOf(page, (byte)what[0], i, stop - i); if (i < 0) { o = (o & ~0x3FFFFL) + stop - 1; continue; }
                o = (o & ~0x3FFFFL) + i; int k = 1; while (k < what.Length && B(o + k) == what[k]) k++; if (k == what.Length) return o;
            }
            return -1;
        }

        /// <summary>Null when it isn't really a file, or nothing useful of it is left.</summary>
        public Lost Try(long a)
        {
            string ext; long n; Health h = Health.Good;
            switch (B(a))
            {
                case 0xFF: ext = "jpg"; n = Jpeg(a, out h); if (n < 2048) n = 0; break; case 0x89: ext = "png"; n = Png(a); break; case '%': ext = "pdf"; n = Pdf(a); break; case 'P': n = Zip(a, out ext); break;
                case 0xD0: n = Ole(a, out ext); break; case 'R': n = Riff(a, out ext); break; case '7': ext = "7z"; n = 32 + Le(a + 12, 8) + Le(a + 20, 8); if (n < 40 || Le(a + 20, 8) > 1 << 28) n = 0; break; default: n = Boxes(a, out ext, out h); break;
            }
            if (n <= 0 || a + n > free.Bytes) return null; return new Lost { ByContent = true, Size = n, State = h, Name = ext, Pieces = free.Pieces(a, n) };
        }

        long Jpeg(long a, out Health h)
        {
            long p = a + 2, most = a + (100L << 20); bool size = false; h = Health.Good;
            while (p < most)
            {
                if (B(p) != 0xFF) return 0; int m = B(p + 1); if (m == 0xFF) { p++; continue; } if (m == 0xD9) return size ? p + 2 - a : 0; if (m < 0xC0 || m >= 0xD0 && m <= 0xD8) return 0;
                long len = Be(p + 2, 2); if (len < 2) return 0; if (m >= 0xC0 && m <= 0xCF && m != 0xC4 && m != 0xC8 && m != 0xCC) { if (Be(p + 5, 2) <= 0 || Be(p + 7, 2) <= 0) return 0; size = true; } p += 2 + len; if (m != 0xDA) continue; if (!size) return 0;
                while (true)      // the picture itself, until the next real marker
                {
                    int b = B(p); if (b < 0 || p >= most) { h = Health.Poor; return p - a; } if (b != 0xFF) { p++; continue; } int k = B(p + 1); if (k == 0 || k >= 0xD0 && k <= 0xD7) { p += 2; continue; } if (k == 0xFF) { p++; continue; }
                    if (k == 0xD9 || k == 0xC4 || k == 0xDA || k == 0xDB || k == 0xDD || k == 0xFE) break; h = Health.Poor; return p - a;      // ran into something else, so only the top of the picture is left
                }
            }
            return 0;
        }
        long Png(long a) { long p = a + 8; if (S(p + 4, 4) != "IHDR") return 0; while (p - a < 500L << 20) { long n = Be(p, 4); string t = S(p + 4, 4); if (n < 0 || n > int.MaxValue || !t.All(c => c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z')) return 0; p += 12 + n; if (t == "IEND") return p - a; } return 0; }
        long Pdf(long a)
        {
            string head = S(a, 1024); int l = head.IndexOf("/Linearized"); if (l > 0) { var m = System.Text.RegularExpressions.Regex.Match(head.Substring(l), @"/L\s+(\d+)"); long n; if (m.Success && long.TryParse(m.Groups[1].Value, out n) && n > 1024 && a + n <= free.Bytes && S(a + n - 32, 32).Contains("%%EOF")) return n; }
            if (!(pdfFrom >= 0 && a >= pdfFrom && a < nextPdf)) { pdfFrom = a; nextPdf = Seek("%%EOF", a, 1L << 30); if (nextPdf < 0) nextPdf = long.MaxValue; } if (nextPdf == long.MaxValue) return 0; long e = nextPdf + 5; while (B(e) == '\r' || B(e) == '\n') e++; return e - a;
        }
        long Zip(long a, out string ext)
        {
            ext = "zip"; if (!(zipFrom >= 0 && a >= zipFrom && a < nextZip)) { zipFrom = a; nextZip = Seek("PK\x05\x06", a, 4L << 30); if (nextZip < 0) nextZip = long.MaxValue; } if (nextZip == long.MaxValue) return 0; long e = nextZip - a, dir = Le(nextZip + 16, 4), size = Le(nextZip + 12, 4), note = Le(nextZip + 20, 2); if (dir + size != e || note < 0) return 0;
            long p = a + dir; for (int i = 0; i < 4000 && p < nextZip && S(p, 4) == "PK\x01\x02"; i++) { int n = (int)Le(p + 28, 2); string s = S(p + 46, Math.Min(n, 40)); if (s.StartsWith("word/")) { ext = "docx"; break; } if (s.StartsWith("xl/")) { ext = "xlsx"; break; } if (s.StartsWith("ppt/")) { ext = "pptx"; break; } if (s == "AndroidManifest.xml") { ext = "apk"; break; } p += 46 + n + Le(p + 30, 2) + Le(p + 32, 2); }
            string first = S(a + 30, 90); if (ext == "zip" && first.StartsWith("mimetype")) ext = first.Contains("epub") ? "epub" : first.Contains("opendocument.text") ? "odt" : first.Contains("spreadsheet") ? "ods" : first.Contains("presentation") ? "odp" : "zip"; return e + 22 + note;
        }
        long Ole(long a, out string ext)
        {
            ext = "doc"; int sh = (int)Le(a + 30, 2); if (sh != 9 && sh != 12) return 0; long ss = 1L << sh, fats = Le(a + 44, 4), last = -1; if (fats < 1 || fats > 100000) return 0;
            for (int i = 0; i < Math.Min(109, fats); i++) { long s = Le(a + 76 + i * 4, 4); if (s > 0xFFFFFFF0) break; for (long k = 0; k < ss / 4; k++) { long v = Le(a + (s + 1) * ss + k * 4, 4); if (v < 0) return 0; if (v != 0xFFFFFFFF) last = Math.Max(last, i * ss / 4 + k); } }
            long size = fats > 109 ? (fats * (ss / 4) + 1) * ss : (last + 2) * ss; string dir = S(a + (Le(a + 48, 4) + 1) * ss, (int)Math.Min(8 * ss, 8192)).Replace("\0", ""); if (dir.Contains("WordDocument")) ext = "doc"; else if (dir.Contains("Workbook") || dir.Contains("Book")) ext = "xls"; else if (dir.Contains("PowerPoint")) ext = "ppt"; else if (dir.Contains("__nameid")) ext = "msg"; else return 0; return last < 1 ? 0 : size;
        }
        long Riff(long a, out string ext)
        {
            string t = S(a + 8, 4); ext = t == "AVI " ? "avi" : t == "WAVE" ? "wav" : t == "WEBP" ? "webp" : null; if (ext == null) return 0; long n = Le(a + 4, 4) + 8; n += n & 1; if (n < 100) return 0;
            while (ext == "avi" && S(a + n, 4) == "RIFF" && S(a + n + 8, 4) == "AVIX") { n += Le(a + n + 4, 4) + 8; n += n & 1; } return n;
        }
        /// <summary>MP4, MOV, HEIC and friends are a row of boxes, each starting with its length.</summary>
        long Boxes(long a, out string ext, out Health h)
        {
            string brand = S(a + 8, 4); ext = brand == "qt  " ? "mov" : brand.StartsWith("M4A") ? "m4a" : brand == "avif" ? "avif" : brand == "crx " ? "cr3" : new[] { "heic", "heix", "mif1", "hevc", "msf1" }.Contains(brand) ? "heic" : brand.StartsWith("3g") ? "3gp" : "mp4"; h = Health.Maybe;
            long p = a; bool index = false, body = false; var ok = new[] { "ftyp", "moov", "mdat", "free", "skip", "wide", "meta", "uuid", "moof", "mfra", "sidx", "styp", "pdin", "udta", "gpmd", "emsg", "pnot", "PICT", "inst" };
            while (p < free.Bytes) { long n = Be(p, 4); string t = S(p + 4, 4); if (!ok.Contains(t)) break; if (n == 1) n = Be(p + 8, 8); if (n < 8 || p + n > free.Bytes) break; if (t == "moov" || t == "meta") index = true; if (t == "mdat") body = true; p += n; }
            if (!body && !(index && ext != "heic")) return 0; if (index) h = Health.Good; else h = Health.Poor; return p - a < 200 ? 0 : p - a;
        }
    }

    public static class Recovery
    {
        /// <summary>Looks through a whole disk or backup. What was found before a stop is kept in <paramref name="found"/>.</summary>
        public static void Scan(ISource s, bool deep, List<Lost> found, IProgress<Progress> progress, CancellationToken cancel)
        {
            var head = Cloner.ReadHead(s); var lay = Layout.Parse(head, head.Length, s.SectorSize, s.Length); var r = new DiskReader(s); var used = new List<Range>(); var starts = new HashSet<long>(); bool any = false;
            var spots = lay.Parts.Where(p => !p.Extended).Select(p => new Range(p.Start, p.Start + p.Length)).ToList(); if (spots.Count == 0) spots.Add(new Range(0, s.Length));     // some sticks are formatted without a partition table
            foreach (var p in spots)
            {
                cancel.ThrowIfCancellationRequested(); if (progress != null) progress.Report(new Progress { Phase = "Looking for deleted files" }); Volume v = null; var mine = new List<Range>();
                try { v = Volume.Open(r, p.Start, Math.Min(p.End, s.Length) - p.Start); if (v != null) mine.AddRange(v.Used()); } catch (VolumeException e) { Log.Error("A partition couldn't be read", e); v = null; }
                if (v == null) continue; any = true; used.AddRange(mine); var free = new FreeSpace(mine, p.Start, p.End); int before = found.Count;
                Action<Func<IEnumerable<Lost>>, string> take = (f, what) => { try { foreach (var x in f()) { Judge(x, r); found.Add(x); if (x.Pieces != null && x.Pieces.Count > 0 && x.State != Health.Poor) starts.Add(x.Pieces[0].Start); if (progress != null && found.Count % 50 == 0) progress.Report(new Progress { Phase = "Found " + found.Count + " deleted files so far" }); } } catch (VolumeException e) { Log.Error(what, e); } };
                take(() => v.Binned(cancel), "The Recycle Bin couldn't be read"); take(() => v.Deleted(free, cancel), "Part of the file list couldn't be read"); Log.Info("Recovery: " + v.Kind + " at " + p.Start + ", " + (found.Count - before) + " deleted files, " + free.Bytes + " bytes free");
            }
            if (!deep) { if (!any) throw new CloneException("Windows' usual file lists are missing or damaged here. Tick the deep search and try again."); return; }
            var all = new FreeSpace(used, 0, s.Length); var look = new DiskReader(s); var cut = new Carver(all, look, cancel); var m = new Meter("Searching empty space", progress); long o = 0; const int Big = 4 << 20; var count = new Dictionary<string, int>();
            while (o < all.Bytes)
            {
                cancel.ThrowIfCancellationRequested(); var b = all.Read(r, o, Big); m.Report(o, all.Bytes); long next = o + b.Length;
                for (int i = 0; i + 512 <= b.Length; i += 512)
                {
                    if (!Sniff.Start(b, i)) continue; long at = o + i, disk = all.Disk(at); if (starts.Contains(disk)) continue; var x = cut.Try(at); if (x == null) continue;
                    string ext = x.Name; int c; count.TryGetValue(ext, out c); count[ext] = ++c; x.Name = ext + " " + c.ToString("0000") + "." + ext; x.Folder = "Found by content"; lock (found) found.Add(x);
                    if (x.State == Health.Poor) continue; long end = (at + x.Size + 511) / 512 * 512; if (end >= next) { next = end; break; } i = (int)(end - o) - 512;
                }
                o = next;
            }
            m.Report(all.Bytes, all.Bytes, true); Log.Info("Deep search: " + string.Join(", ", count.Select(x => x.Value + " " + x.Key).ToArray()));
        }

        /// <summary>A file whose first bytes don't belong to it has been written over.</summary>
        static void Judge(Lost x, DiskReader r)
        {
            if (x.Inline != null || x.Pieces == null || x.Pieces.Count == 0 || x.Pieces[0].Start < 0 || x.State == Health.Poor) return;
            try { var b = r.Read(x.Pieces[0].Start, (int)Math.Min(4096, x.Pieces[0].End - x.Pieces[0].Start)); if (Sniff.Fits(x.Name, b) == false || b.All(c => c == 0)) x.State = Health.Poor; } catch (VolumeException) { x.State = Health.Poor; }
        }

        public static void Save(Lost x, DiskReader r, Stream to, CancellationToken cancel)
        {
            if (x.Copy != null) { x.Copy(to, cancel); return; } if (x.Inline != null) { to.Write(x.Inline, 0, x.Inline.Length); return; } var zero = new byte[1 << 16];
            foreach (var p in x.Pieces) for (long o = p.Start; o < p.End; ) { cancel.ThrowIfCancellationRequested(); int n = (int)Math.Min(p.Start < 0 ? zero.Length : Cloner.Chunk, p.End - o); to.Write(p.Start < 0 ? zero : r.Read(o, n), 0, n); o += n; }
        }

        public static int SaveAll(List<Lost> l, DiskReader r, string folder, List<string> bad, IProgress<string> say, CancellationToken cancel)
        {
            int n = 0;
            foreach (var x in l)
            {
                cancel.ThrowIfCancellationRequested(); string dir = folder; foreach (var s in x.Folder.Split(new[] { '\\' }).Where(s => s != "")) if (dir.Length < 180) dir = Path.Combine(dir, Extractor.SafeName(s)); string name = Extractor.SafeName(x.Name), at = Path.Combine(dir, name); int k = 2; bool ok = false;
                try
                {
                    Directory.CreateDirectory(dir); while (File.Exists(at) || Directory.Exists(at)) at = Path.Combine(dir, Path.GetFileNameWithoutExtension(name) + " (" + k++ + ")" + Path.GetExtension(name));
                    if (say != null) say.Report("Saving " + (n + 1) + " of " + l.Count + ": " + x.Name); using (var f = File.Create(at)) Save(x, r, f, cancel); ok = true; n++; if (x.Modified.HasValue) try { File.SetLastWriteTime(at, x.Modified.Value); } catch (Exception) { }
                }
                catch (VolumeException e) { bad.Add(x.Name + " (" + e.Message + ")"); } catch (UnauthorizedAccessException e) { bad.Add(x.Name + " (" + e.Message + ")"); }
                catch (IOException e) { if ((e.HResult & 0xFFFF) == 112) throw new CloneException("The drive you're saving to is full. " + n + " files were saved."); bad.Add(x.Name + " (" + e.Message + ")"); }
                finally { if (!ok) try { File.Delete(at); } catch (Exception) { } }
            }
            return n;
        }
    }
}
