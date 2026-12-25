// Windows side: finding USB drives, locking them, and reading and writing raw sectors.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace StickTwin
{
    public class UsbDrive
    {
        public int Number;
        public string Name = "", Serial = "", Letters = "";
        public long Size;
        public int SectorSize = 512;
        public bool Removable;
        public override string ToString()
        {
            return Name + "  ·  " + Text.Size(Size) + (Letters == "" ? "" : "  ·  " + Letters);
        }
        public bool SameAs(UsbDrive o)
        {
            return o != null && Number == o.Number && Name == o.Name && Serial == o.Serial && Size == o.Size && SectorSize == o.SectorSize;
        }
    }

    public interface IDriveProvider
    {
        List<UsbDrive> List();
        /// <summary>Numbers of the physical disks that hold this file or folder. Empty for network paths.</summary>
        HashSet<int> DisksOf(string path);
        /// <summary>inUse is true when other programs have files open on the source.</summary>
        ISource OpenSource(UsbDrive d, out bool inUse);
        ITarget OpenTarget(UsbDrive d);
        void KeepAwake(bool on);
    }

    static class Native
    {
        public const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
        public const uint NO_BUFFERING = 0x20000000, WRITE_THROUGH = 0x80000000;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inb, int inSize, byte[] outb, int outSize, out int ret, IntPtr ov);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ReadFile(SafeFileHandle h, IntPtr buf, int n, out int got, IntPtr ov);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WriteFile(SafeFileHandle h, IntPtr buf, int n, out int put, IntPtr ov);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetFilePointerEx(SafeFileHandle h, long dist, IntPtr np, uint method);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr VirtualAlloc(IntPtr a, UIntPtr n, uint type, uint prot);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool VirtualFree(IntPtr a, UIntPtr n, uint type);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern IntPtr FindFirstVolumeW(StringBuilder name, int n);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool FindNextVolumeW(IntPtr h, StringBuilder name, int n);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool FindVolumeClose(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetVolumePathNamesForVolumeNameW(string vol, [Out] char[] names, int n, out int need);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetVolumePathNameW(string path, StringBuilder root, int n);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetVolumeNameForVolumeMountPointW(string root, StringBuilder vol, int n);
        [DllImport("kernel32.dll")]
        public static extern uint SetThreadExecutionState(uint f);
        [DllImport("kernel32.dll")]
        public static extern uint SetErrorMode(uint m);

        public static SafeFileHandle Open(string path, uint access, uint flags)
        {
            return CreateFileW(path, access, 3 /* share read+write */, IntPtr.Zero, 3 /* open existing */, flags, IntPtr.Zero);
        }
        public static bool Ioctl(SafeFileHandle h, uint code, byte[] outb = null, byte[] inb = null)
        {
            int r;
            return DeviceIoControl(h, code, inb, inb == null ? 0 : inb.Length, outb, outb == null ? 0 : outb.Length, out r, IntPtr.Zero);
        }
    }

    /// <summary>Raw, unbuffered access to a disk, using page-aligned memory as Windows requires.</summary>
    public sealed class RawDisk : ISource, ITarget
    {
        const int MaxBadSectors = 2000;
        readonly SafeFileHandle h; IntPtr mem; readonly List<SafeFileHandle> locks; readonly bool forWrite, borrowed;
        public long Length { get; private set; }
        public int SectorSize { get; private set; }
        public long BadSectors { get; private set; }
        public bool IsDevice { get { return true; } }
        public long Capacity { get { return Length; } }

        public RawDisk(string path, long length, int sector, bool write, List<SafeFileHandle> locks)
        {
            this.locks = locks; forWrite = write; Length = length; SectorSize = sector;
            h = Native.Open(path, Native.GENERIC_READ | (write ? Native.GENERIC_WRITE : 0), Native.NO_BUFFERING | (write ? Native.WRITE_THROUGH : 0));
            if (h.IsInvalid)
            {
                int e = Marshal.GetLastWin32Error();
                CloseLocks();
                throw Explain(e, write);
            }
            Alloc();
        }
        RawDisk(RawDisk shared, long length)
        {
            h = shared.h; borrowed = true; Length = length; SectorSize = shared.SectorSize; Alloc();
        }
        void Alloc()
        {
            mem = Native.VirtualAlloc(IntPtr.Zero, (UIntPtr)(uint)Cloner.Chunk, 0x3000, 4);
            if (mem == IntPtr.Zero) throw new OutOfMemoryException();
        }

        int Seek(long off) { return Native.SetFilePointerEx(h, off, IntPtr.Zero, 0) ? 0 : Marshal.GetLastWin32Error(); }

        int TryRead(long off, int at, int count, byte[] buf)
        {
            int e = Seek(off); if (e != 0) return e;
            int got;
            if (!Native.ReadFile(h, mem, count, out got, IntPtr.Zero)) return Marshal.GetLastWin32Error();
            if (got != count) return 38;
            Marshal.Copy(mem, buf, at, count);
            return 0;
        }
        static bool IsBadSpot(int e) { return e == 23 || e == 27 || e == 30 || e == 1117; }

        public void Read(long offset, byte[] buf, int count)
        {
            int n = (count + SectorSize - 1) / SectorSize * SectorSize;
            if (n > buf.Length) throw new ArgumentException("count");
            int e = TryRead(offset, 0, n, buf);
            if (e == 0) return;
            if (!IsBadSpot(e)) throw Explain(e, false);
            // Something in here can't be read. Narrow it down so only the damaged sectors are lost.
            const int step = 65536;
            for (int o = 0; o < n; o += step)
            {
                int c = Math.Min(step, n - o);
                e = TryRead(offset + o, o, c, buf);
                if (e == 0) continue;
                if (!IsBadSpot(e)) throw Explain(e, false);
                for (int s = o; s < o + c; s += SectorSize)
                {
                    e = TryRead(offset + s, s, SectorSize, buf);
                    if (e != 0 && IsBadSpot(e)) e = TryRead(offset + s, s, SectorSize, buf);
                    if (e == 0) continue;
                    if (!IsBadSpot(e)) throw Explain(e, false);
                    Array.Clear(buf, s, SectorSize);
                    if (++BadSectors > MaxBadSectors)
                        throw new CloneException("This USB has too many damaged spots to copy reliably. It's probably failing.");
                }
            }
        }

        public void Write(long offset, byte[] buf, int count)
        {
            for (int at = 0; at < count; )
            {
                int c = Math.Min(Cloner.Chunk, count - at), put;
                int e = Seek(offset + at); if (e != 0) throw Explain(e, true);
                Marshal.Copy(buf, at, mem, c);
                if (!Native.WriteFile(h, mem, c, out put, IntPtr.Zero)) throw Explain(Marshal.GetLastWin32Error(), true);
                if (put != c) throw new CloneException("The target USB stopped accepting data. It may be full, faulty or unplugged.");
                at += c;
            }
        }
        public void Finish() { }
        // Same handle, so the volumes stay locked and Windows can't change anything before the check.
        public ISource OpenForVerify(long length) { return new RawDisk(this, length); }

        void CloseLocks()
        {
            if (locks == null) return;
            foreach (var l in locks) l.Dispose();
            locks.Clear();
        }
        public void Dispose()
        {
            if (mem != IntPtr.Zero) { Native.VirtualFree(mem, UIntPtr.Zero, 0x8000); mem = IntPtr.Zero; }
            if (borrowed) return;
            if (forWrite && !h.IsInvalid && !h.IsClosed) Native.Ioctl(h, 0x70140);  // re-read the partition table
            CloseLocks();
            h.Dispose();
        }

        public static CloneException Explain(int e, bool writing)
        {
            string which = writing ? "target" : "source", why;
            switch (e)
            {
                case 5: why = writing ? "Windows refused access to the target USB. Close anything using it and check that it isn't write-protected."
                                      : "Windows refused access. Run StickTwin as administrator."; break;
                case 19: why = "The target USB is write-protected. If it has a lock switch, slide it and try again."; break;
                case 2: case 3: case 21: case 31: case 55: case 433: case 1006: case 1110: case 1167:
                    why = "The " + which + " USB was unplugged or stopped responding."; break;
                case 32: case 33: why = "Another program is using the " + which + " USB. Close it and try again."; break;
                default: why = "The " + which + " USB reported an error: " + new Win32Exception(e).Message + " (code " + e + ")"; break;
            }
            return new CloneException(why);
        }
    }

    public class WindowsDrives : IDriveProvider
    {
        readonly int[] buses;
        /// <summary>7 = USB, 12 = SD card. Internal disks are never listed. The tests pass 15, a virtual disk.</summary>
        public WindowsDrives(params int[] buses) { this.buses = buses.Length > 0 ? buses : new[] { 7, 12 }; Native.SetErrorMode(0x8001); }   // no "insert a disk" pop-ups for empty card readers

        class Volume { public string Path; public List<string> Mounts = new List<string>(); public HashSet<int> Disks; }

        static HashSet<int> DisksOfVolume(string volPath)
        {
            var set = new HashSet<int>();
            using (var h = Native.Open(volPath.TrimEnd('\\'), 0, 0))
            {
                if (h.IsInvalid) return set;
                var b = new byte[12];
                if (Native.Ioctl(h, 0x2D1080, b) && BitConverter.ToInt32(b, 0) == 7) set.Add(BitConverter.ToInt32(b, 4));
                var x = new byte[8 + 24 * 64];
                if (Native.Ioctl(h, 0x560000, x))
                    for (int i = 0; i < Math.Min(64, BitConverter.ToInt32(x, 0)); i++) set.Add(BitConverter.ToInt32(x, 8 + 24 * i));
            }
            return set;
        }

        static List<Volume> Volumes()
        {
            var list = new List<Volume>();
            var sb = new StringBuilder(260);
            IntPtr f = Native.FindFirstVolumeW(sb, sb.Capacity);
            if (f == new IntPtr(-1)) throw new CloneException("Windows couldn't list its drives, so it isn't safe to continue.");
            try
            {
                do
                {
                    var v = new Volume { Path = sb.ToString() };
                    var c = new char[2048]; int need;
                    if (Native.GetVolumePathNamesForVolumeNameW(v.Path, c, c.Length, out need))
                        v.Mounts = new string(c, 0, Math.Min(need, c.Length)).Split('\0').Where(s => s != "").ToList();
                    v.Disks = DisksOfVolume(v.Path);
                    list.Add(v);
                } while (Native.FindNextVolumeW(f, sb, sb.Capacity));
            }
            finally { Native.FindVolumeClose(f); }
            return list;
        }

        public HashSet<int> DisksOf(string path)
        {
            var root = new StringBuilder(1024); var vol = new StringBuilder(260);
            if (!Native.GetVolumePathNameW(path, root, root.Capacity)) return new HashSet<int>();
            if (!Native.GetVolumeNameForVolumeMountPointW(root.ToString(), vol, vol.Capacity)) return new HashSet<int>();
            return DisksOfVolume(vol.ToString());
        }

        static string Str(byte[] b, int at)
        {
            int o = BitConverter.ToInt32(b, at);
            if (o <= 0 || o >= b.Length) return "";
            int e = o; while (e < b.Length && b[e] != 0) e++;
            return Encoding.ASCII.GetString(b, o, e - o).Trim();
        }

        UsbDrive Query(int n)
        {
            using (var h = Native.Open(@"\\.\PhysicalDrive" + n, 0, 0))
            {
                if (h.IsInvalid) return null;
                var d = new byte[1024];
                if (!Native.Ioctl(h, 0x2D1400, d, new byte[12])) return null;
                int bus = BitConverter.ToInt32(d, 28);
                if (Array.IndexOf(buses, bus) < 0) return null;
                var g = new byte[256];
                if (!Native.Ioctl(h, 0x700A0, g)) return null;     // card reader with no card in it
                var u = new UsbDrive
                {
                    Number = n, Removable = d[10] != 0,
                    SectorSize = BitConverter.ToInt32(g, 20), Size = BitConverter.ToInt64(g, 24),
                    Name = (Str(d, 12) + " " + Str(d, 16)).Trim(), Serial = Str(d, 24)
                };
                if (u.Name == "") u.Name = bus == 12 ? "SD card" : "USB drive";
                return u.Size > 0 && (u.SectorSize == 512 || u.SectorSize == 4096) ? u : null;
            }
        }

        public List<UsbDrive> List()
        {
            var sys = DisksOf(Environment.SystemDirectory);
            if (sys.Count == 0) throw new CloneException("StickTwin couldn't tell which disk Windows is on, so it won't list any drives.");
            var vols = Volumes();
            var list = new List<UsbDrive>();
            for (int n = 0; n < 64; n++)
            {
                if (sys.Contains(n)) continue;                     // never offer the disk Windows runs from
                var u = Query(n);
                if (u == null) continue;
                u.Letters = string.Join(" ", vols.Where(v => v.Disks.Contains(n)).SelectMany(v => v.Mounts)
                    .Where(m => m.Length == 3).Select(m => m.Substring(0, 2)).OrderBy(m => m).ToArray());
                list.Add(u);
            }
            return list;
        }

        void Recheck(UsbDrive d)
        {
            if (DisksOf(Environment.SystemDirectory).Contains(d.Number) || !d.SameAs(Query(d.Number)))
                throw new CloneException("The drives changed since you picked them. Refresh the list and choose again. Nothing was erased.");
        }

        static SafeFileHandle Lock(string vol, bool write, int tries)
        {
            var h = Native.Open(vol.TrimEnd('\\'), Native.GENERIC_READ | (write ? Native.GENERIC_WRITE : 0), 0);
            if (h.IsInvalid) { h.Dispose(); return null; }
            for (int i = 0; i < tries; i++)
            {
                if (Native.Ioctl(h, 0x90018)) return h;
                Thread.Sleep(250);
            }
            h.Dispose();
            return null;
        }

        public ISource OpenSource(UsbDrive d, out bool inUse)
        {
            Recheck(d);
            inUse = false;
            var locks = new List<SafeFileHandle>();
            foreach (var v in Volumes().Where(v => v.Disks.Contains(d.Number)))
            {
                var l = Lock(v.Path, false, 6);
                if (l == null) inUse = true; else locks.Add(l);
            }
            return new RawDisk(@"\\.\PhysicalDrive" + d.Number, d.Size, d.SectorSize, false, locks);
        }

        public ITarget OpenTarget(UsbDrive d)
        {
            Recheck(d);
            var locks = new List<SafeFileHandle>();
            try
            {
                foreach (var v in Volumes().Where(v => v.Disks.Contains(d.Number)))
                {
                    var l = Lock(v.Path, true, 16);
                    if (l == null)
                        throw new CloneException("Something is using the target USB" + (v.Mounts.Count > 0 ? " (" + v.Mounts[0] + ")" : "") +
                            ". Close any files, folders or programs open on it and try again. Nothing was erased.");
                    locks.Add(l);
                }
                Recheck(d);
                // All locked, so nobody loses open files. Now detach the old volumes.
                foreach (var l in locks) Native.Ioctl(l, 0x90020);
            }
            catch { foreach (var l in locks) l.Dispose(); throw; }
            return new RawDisk(@"\\.\PhysicalDrive" + d.Number, d.Size, d.SectorSize, true, locks);
        }

        public void KeepAwake(bool on) { Native.SetThreadExecutionState(on ? 0x80000001u : 0x80000000u); }
    }
}
