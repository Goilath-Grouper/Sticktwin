// Repeat backups that only save what changed, and searching every backup by file name.
// A .stset file is a list of fingerprints, one for every 4 MB of the USB. The pieces themselves sit in a folder beside it, shared by every backup there.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace StickTwin
{
    public static class Sets
    {
        public const string Magic = "STSET001", Ext = ".stset", Shared = "StickTwin pieces"; public const int Piece = Cloner.Chunk; internal static readonly byte[] Blank = new byte[32];
        public static string FolderFor(string file) { return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file)), Shared); }
        internal static string Hex(byte[] h) { var s = new StringBuilder(64); foreach (byte b in h) s.Append(b.ToString("x2")); return s.ToString(); }
        internal static string PathOf(string folder, byte[] h) { string x = Hex(h); return Path.Combine(folder, x.Substring(0, 2), x + ".gz"); }
        static CloneException Bad() { return new CloneException("This backup's list is damaged or incomplete."); }

        internal static void Write(string file, long length, List<byte[]> l)
        {
            var m = new MemoryStream(); m.Write(Encoding.ASCII.GetBytes(Magic), 0, 8); m.Write(BitConverter.GetBytes(Piece), 0, 4); m.Write(BitConverter.GetBytes(length), 0, 8); m.Write(BitConverter.GetBytes(l.Count), 0, 4); foreach (var h in l) m.Write(h, 0, 32);
            using (var s = new SHA256CryptoServiceProvider()) { var h = s.ComputeHash(m.ToArray()); m.Write(h, 0, 32); } using (var f = new FileStream(file, FileMode.Create, FileAccess.Write)) { m.WriteTo(f); f.Flush(true); }
        }
        internal static List<byte[]> Read(string file, out long length)
        {
            if (new FileInfo(file).Length > 64 << 20) throw Bad(); var b = File.ReadAllBytes(file); if (b.Length < 56 || Encoding.ASCII.GetString(b, 0, 8) != Magic || BitConverter.ToInt32(b, 8) != Piece) throw Bad(); length = BitConverter.ToInt64(b, 12); int n = BitConverter.ToInt32(b, 20);
            if (n < 0 || b.Length != 24L + n * 32L + 32 || length < 0 || (length + Piece - 1) / Piece != n) throw Bad(); using (var s = new SHA256CryptoServiceProvider()) if (!s.ComputeHash(b, 0, b.Length - 32).SequenceEqual(b.Skip(b.Length - 32))) throw Bad();
            var l = new List<byte[]>(n); for (int i = 0; i < n; i++) { var h = new byte[32]; Array.Copy(b, 24 + i * 32, h, 0, 32); l.Add(h); } return l;
        }
        /// <summary>Deletes pieces that no backup in the folder uses any more. Does nothing if any backup's list can't be read.</summary>
        public static int Prune(string folder)
        {
            string at = Path.Combine(folder, Shared); if (!Directory.Exists(at)) return 0; var keep = new HashSet<string>(); long n; foreach (var f in Directory.GetFiles(folder, "*" + Ext)) foreach (var h in Read(f, out n)) keep.Add(Hex(h)); int gone = 0;
            foreach (var d in Directory.GetDirectories(at)) foreach (var f in Directory.GetFiles(d)) { string name = Path.GetFileNameWithoutExtension(f); if (name.Length == 64 && f.EndsWith(".gz") && !keep.Contains(name) || f.EndsWith(".partial")) try { File.Delete(f); gone++; } catch (IOException) { } } Log.Info("Removed " + gone + " backup pieces that nothing uses"); return gone;
        }
    }

    public class SetSource : ISource
    {
        readonly List<byte[]> list; readonly string folder; readonly byte[][] held = new byte[3][]; readonly int[] which = { -1, -1, -1 }; int turn; readonly SHA256CryptoServiceProvider sha = new SHA256CryptoServiceProvider();
        public SetSource(string file, int sectorSize = 512) { long n; list = Sets.Read(file, out n); Length = n; folder = Sets.FolderFor(file); SectorSize = sectorSize; }
        internal SetSource(List<byte[]> l, long length, string folder) { list = l; Length = length; this.folder = folder; SectorSize = 512; }
        public long Length { get; private set; } public int SectorSize { get; private set; } public long BadSectors { get { return 0; } }
        byte[] Get(int i)
        {
            int k = Array.IndexOf(which, i); if (k >= 0) return held[k]; int size = (int)Math.Min(Sets.Piece, Length - (long)i * Sets.Piece); var b = new byte[size]; var h = list[i];
            if (!h.SequenceEqual(Sets.Blank))
            {
                string f = Sets.PathOf(folder, h); if (!File.Exists(f)) throw new CloneException("Part of this backup is missing. Keep the “" + Sets.Shared + "” folder next to it."); bool ok = false;
                try { using (var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16)) using (var z = new GZipStream(s, CompressionMode.Decompress)) ok = Streams.Fill(z, b, size) == size && sha.ComputeHash(b).SequenceEqual(h); } catch (InvalidDataException) { }
                if (!ok) { try { File.Move(f, f + ".damaged"); } catch (IOException) { } throw new CloneException("Part of this backup is damaged, and was set aside. If you still have the USB, back it up again to replace it."); }
            }
            turn = (turn + 1) % 3; held[turn] = b; which[turn] = i; return b;
        }
        public void Read(long o, byte[] buf, int count)
        {
            if (o < 0 || o + count > Length) throw new CloneException("The image ended too early. It may be incomplete."); int got = 0;
            while (got < count) { int i = (int)((o + got) / Sets.Piece), at = (int)((o + got) % Sets.Piece); var p = Get(i); int n = Math.Min(count - got, p.Length - at); Array.Copy(p, at, buf, got, n); got += n; }
        }
        public void Dispose() { sha.Dispose(); }
    }

    public class SetTarget : ITarget
    {
        readonly string file, folder; readonly List<byte[]> list = new List<byte[]>(); long length; readonly SHA256CryptoServiceProvider sha = new SHA256CryptoServiceProvider(); public long Fresh, Same;
        public SetTarget(string file) { this.file = file; folder = Sets.FolderFor(file); Directory.CreateDirectory(folder); }
        public bool IsDevice { get { return false; } } public long Capacity { get { return long.MaxValue; } } public int SectorSize { get { return 512; } }
        public void Write(long offset, byte[] b, int at, int n)
        {
            if (offset != length || offset % Sets.Piece != 0 || n > Sets.Piece) throw new InvalidOperationException("Pieces have to arrive in order."); length += n; bool blank = true; for (int i = at; i < at + n; i++) if (b[i] != 0) { blank = false; break; } if (blank) { list.Add(Sets.Blank); return; }
            var h = sha.ComputeHash(b, at, n); list.Add(h); string f = Sets.PathOf(folder, h); if (File.Exists(f)) { Same += n; return; } Directory.CreateDirectory(Path.GetDirectoryName(f)); string t = f + ".partial";
            using (var s = new FileStream(t, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16)) { using (var z = new GZipStream(s, CompressionLevel.Fastest, true)) z.Write(b, at, n); } File.Move(t, f); Fresh += n;
        }
        public void Finish() { }
        public ISource OpenForVerify(long l) { return new SetSource(list, l, folder); }
        public void Keep() { Sets.Write(file + ".partial", length, list); if (File.Exists(file)) File.Delete(file); File.Move(file + ".partial", file); }
        public void Dispose() { sha.Dispose(); }
    }

    // ---------------------------------------------------------------- finding files in backups
    public class Listed { public string Path, Backup; public long Size; public DateTime? When; }

    /// <summary>Remembers the file list of each backup, so packed ones only have to be opened once.</summary>
    public static class FileLists
    {
        public static string Home;      // set at start-up, next to the settings
        static string CacheFor(string backup)
        {
            var i = new FileInfo(backup); using (var s = new SHA256CryptoServiceProvider()) return Path.Combine(Home, Sets.Hex(s.ComputeHash(Encoding.UTF8.GetBytes(i.FullName.ToLowerInvariant() + "|" + i.Length + "|" + i.LastWriteTimeUtc.Ticks))).Substring(0, 32) + ".txt");
        }
        public static List<Listed> Walk(ISource s, CancellationToken cancel)
        {
            var l = new List<Listed>(); var head = Cloner.ReadHead(s); var lay = Layout.Parse(head, head.Length, s.SectorSize, s.Length); var r = new DiskReader(s); foreach (var v in Volumes(s)) Under(v, v.Root, "", l, 0, cancel); return l;
        }
        public static List<Volume> Volumes(ISource s)
        {
            var head = Cloner.ReadHead(s); var lay = Layout.Parse(head, head.Length, s.SectorSize, s.Length); var spots = lay.Parts.Where(p => !p.Extended).Select(p => new Range(p.Start, p.Start + p.Length)).ToList(); if (spots.Count == 0) spots.Add(new Range(0, s.Length)); var l = new List<Volume>();
            foreach (var p in spots) try { var v = Volume.Open(new DiskReader(s), p.Start, Math.Min(p.End, s.Length) - p.Start); if (v != null) l.Add(v); } catch (VolumeException) { } return l;
        }
        static void Under(Volume v, Entry d, string path, List<Listed> l, int depth, CancellationToken cancel)
        {
            if (depth > 60 || l.Count > 3000000) return; List<Entry> inside; try { inside = v.List(d); } catch (VolumeException) { return; } cancel.ThrowIfCancellationRequested();
            foreach (var e in inside) if (e.IsDir) { if (depth > 0 || !e.Name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase)) Under(v, e, path + e.Name + "\\", l, depth + 1, cancel); } else l.Add(new Listed { Path = path + e.Name, Size = e.Size, When = e.Modified });
        }
        public static void Save(string backup, List<Listed> l)
        {
            if (Home == null) return; try { Directory.CreateDirectory(Home); File.WriteAllLines(CacheFor(backup), l.Select(x => x.Size + "\t" + (x.When.HasValue ? x.When.Value.Ticks : 0) + "\t" + x.Path.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ')).ToArray(), new UTF8Encoding(false)); } catch (Exception e) { Log.Error("The file list couldn't be kept", e); }
        }
        static List<Listed> Load(string backup)
        {
            try { string f = CacheFor(backup); if (!File.Exists(f)) return null; return File.ReadAllLines(f, Encoding.UTF8).Select(x => x.Split(new[] { '\t' })).Where(x => x.Length == 3).Select(x => new Listed { Size = long.Parse(x[0]), When = x[1] == "0" ? (DateTime?)null : new DateTime(long.Parse(x[1])), Path = x[2] }).ToList(); } catch (Exception e) { Log.Error("A file list couldn't be read", e); return null; }
        }
        public static List<Listed> Of(string backup, IProgress<Progress> pr, CancellationToken cancel)
        {
            var l = Load(backup); if (l != null) return l; if (pr != null) pr.Report(new Progress { Phase = "Reading the file list of " + Path.GetFileName(backup) }); using (var s = new OpenBackup(backup, null, pr, cancel)) l = Walk(s.Source, cancel); Save(backup, l); return l;
        }
        public static bool IsBackup(string f) { string n = f.ToLowerInvariant(); return n.EndsWith(".img") || n.EndsWith(".img.gz") || n.EndsWith(Sets.Ext); }
        static IEnumerable<string> Files(string folder, int depth = 0)
        {
            string[] f = { }, d = { }; try { f = Directory.GetFiles(folder); d = Directory.GetDirectories(folder); } catch (Exception) { } foreach (var x in f) yield return x;
            if (depth < 4) foreach (var x in d) if (!Path.GetFileName(x).Equals(Sets.Shared, StringComparison.OrdinalIgnoreCase)) foreach (var y in Files(x, depth + 1)) yield return y;
        }
        /// <summary>Every backup in the folders, newest first, whose files match all the words. Backups that couldn't be read land in <paramref name="bad"/>.</summary>
        public static List<Listed> Search(IEnumerable<string> folders, string words, List<string> bad, IProgress<Progress> pr, CancellationToken cancel, out int backups)
        {
            var all = folders.SelectMany(f => Files(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(); var hits = new List<Listed>(); backups = 0; int locks = all.Count(f => f.EndsWith(".stwin", StringComparison.OrdinalIgnoreCase)); if (locks > 0) bad.Add(locks + (locks == 1 ? " locked backup was" : " locked backups were") + " skipped"); var w = words.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var f in all.Where(IsBackup).OrderByDescending(f => File.GetLastWriteTimeUtc(f)))
            {
                cancel.ThrowIfCancellationRequested(); try { backups++; foreach (var x in Of(f, pr, cancel)) if (w.All(y => x.Path.IndexOf(y, StringComparison.CurrentCultureIgnoreCase) >= 0)) { x.Backup = f; hits.Add(x); } } catch (OperationCanceledException) { throw; } catch (Exception e) { Log.Error("Couldn't search " + f, e); bad.Add(Path.GetFileName(f) + ": " + e.Message); }
            }
            return hits;
        }
        /// <summary>Saves chosen files out of their backups.</summary>
        public static int Save(List<Listed> l, string to, List<string> bad, IProgress<Progress> pr, CancellationToken cancel)
        {
            int n = 0;
            foreach (var g in l.GroupBy(x => x.Backup))
                using (var s = new OpenBackup(g.Key, null, pr, cancel))
                {
                    var vols = Volumes(s.Source); foreach (var x in g)
                    {
                        pr.Report(new Progress { Phase = "Saving " + System.IO.Path.GetFileName(x.Path) }); bool found = false;
                        foreach (var v in vols) { Entry at = v.Root; foreach (var part in x.Path.Split(new[] { '\\' })) { at = at == null ? null : v.List(at).FirstOrDefault(e => e.Name.Replace('\t', ' ') == part); } if (at == null || at.IsDir) continue; n += Extractor.Save(v, new List<Entry> { at }, to, bad, null, cancel); found = true; break; }
                        if (!found) bad.Add(x.Path + " isn't in the backup any more");
                    }
                }
            return n;
        }
    }

    /// <summary>Opens any backup so it can be read from anywhere. Packed ones are unpacked to a temporary file first, which is deleted afterwards.</summary>
    public class OpenBackup : IDisposable
    {
        public readonly ISource Source; readonly string temp;
        public OpenBackup(string file, string password, IProgress<Progress> pr, CancellationToken cancel)
        {
            var k = ImageFile.KindOf(file); if (k == ImageKind.Set) { Source = new SetSource(file); return; } if (k == ImageKind.Raw) { Source = new RawImageSource(file); return; }
            temp = Path.Combine(Path.GetTempPath(), "sticktwin-open-" + Guid.NewGuid().ToString("N") + ".img"); bool ok = false; try { ImageFile.Measure(file, password, pr, cancel, temp); Source = new RawImageSource(temp); ok = true; } finally { if (!ok) Gone(); }
        }
        void Gone() { if (temp != null) try { File.Delete(temp); } catch (IOException) { } }
        public void Dispose() { Source.Dispose(); Gone(); }
    }

    // ---------------------------------------------------------------- comparing two USBs
    public class Diff { public string Path, What; public int Kind; public long Size; }      // 0 only on the first, 1 only on the second, 2 different
    public static class Compare
    {
        static void Under(DirectoryInfo d, string path, Dictionary<string, FileInfo> l, List<string> bad, CancellationToken c)
        {
            FileSystemInfo[] inside; try { inside = d.GetFileSystemInfos(); } catch (Exception e) { if (!(e is UnauthorizedAccessException) && !(e is IOException)) throw; bad.Add(path); return; } c.ThrowIfCancellationRequested();
            foreach (var x in inside) { var s = x as DirectoryInfo; if (s == null) l[path + x.Name] = (FileInfo)x; else if ((s.Attributes & FileAttributes.ReparsePoint) == 0 && !(path == "" && (s.Name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) || s.Name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase)))) Under(s, path + x.Name + "\\", l, bad, c); }
        }
        static bool Equal(FileInfo a, FileInfo b, CancellationToken c, Action<int> step)
        {
            var x = new byte[1 << 20]; var y = new byte[1 << 20]; using (var p = new FileStream(a.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) using (var q = new FileStream(b.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                while (true) { c.ThrowIfCancellationRequested(); int n = Streams.Fill(p, x, x.Length), m = Streams.Fill(q, y, y.Length); step(n); if (n != m) return false; if (n == 0) return true; for (int i = 0; i < n; i++) if (x[i] != y[i]) return false; }
        }
        /// <summary>Files of the same size and date count as the same, unless every one is to be read. Same size with another date is always settled by reading.</summary>
        public static List<Diff> Run(string a, string b, bool readAll, List<string> bad, out int same, IProgress<Progress> pr, CancellationToken c)
        {
            if (pr != null) pr.Report(new Progress { Phase = "Listing the files" }); var x = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase); var y = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase); Under(new DirectoryInfo(a), "", x, bad, c); Under(new DirectoryInfo(b), "", y, bad, c);
            var l = new List<Diff>(); var look = new List<string>(); same = 0;
            foreach (var f in x) { FileInfo g; if (!y.TryGetValue(f.Key, out g)) l.Add(new Diff { Path = f.Key, Kind = 0, Size = f.Value.Length }); else if (f.Value.Length != g.Length) l.Add(new Diff { Path = f.Key, Kind = 2, Size = f.Value.Length, What = Text.Size(f.Value.Length) + " and " + Text.Size(g.Length) }); else if (readAll || Math.Abs((f.Value.LastWriteTimeUtc - g.LastWriteTimeUtc).TotalSeconds) > 2.1) look.Add(f.Key); else same++; }
            foreach (var g in y) if (!x.ContainsKey(g.Key)) l.Add(new Diff { Path = g.Key, Kind = 1, Size = g.Value.Length }); long total = look.Sum(f => x[f].Length), done = 0; var m = new Meter("Comparing", pr);
            foreach (var f in look) try { long start = done; if (Equal(x[f], y[f], c, n => { done += n; m.Report(done, total); })) same++; else l.Add(new Diff { Path = f, Kind = 2, Size = x[f].Length, What = "same size, other contents" }); done = start + x[f].Length; } catch (Exception e) { if (!(e is UnauthorizedAccessException) && !(e is IOException)) throw; bad.Add(f); }
            return l.OrderBy(d => d.Kind == 2 ? -1 : d.Kind).ThenBy(d => d.Path, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
    }
}
