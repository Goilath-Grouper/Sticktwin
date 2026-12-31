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
        public string Key { get { return Name + "|" + Serial + "|" + Size; } }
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

    /// <summary>One partition as Windows sees it.</summary>
    public class UsbPart { public string Path, Folder, Info; public int Number; public override string ToString() { return Info; } }

    public interface IDriveProvider
    {
        MultiInfo Multiboot(UsbDrive d);
        void SetUpMultiboot(UsbDrive d, bool update, IProgress<Progress> progress, CancellationToken cancel);
        void AddSystem(UsbDrive d, string file, bool verify, IProgress<Progress> progress, CancellationToken cancel);
        string MountIso(string file);            // returns the new drive, such as E:\
        void UnmountIso(string folder);
        List<UsbPart> Parts(UsbDrive d);
        void SetLetter(UsbPart p, char letter);  // changes the letter if it already has one
        void RemoveLetter(UsbPart p);
        List<UsbDrive> List();
        /// <summary>Numbers of the physical disks that hold this file or folder. Empty for network paths.</summary>
        HashSet<int> DisksOf(string path);
        /// <summary>inUse is true when other programs have files open on the source.</summary>
        ISource OpenSource(UsbDrive d, out bool inUse);
        ITarget OpenTarget(UsbDrive d);
        void KeepAwake(bool on);
        /// <summary>Waits for Windows to open the drive, gives it a letter if it has none, and returns that folder (or null).</summary>
        string Folder(UsbDrive d);
        void Format(UsbDrive d, string system, string label);
        void StretchNtfs(UsbDrive d);
        bool IsWindowsIso(string iso);
        void MakeWindowsUsb(string iso, UsbDrive d, bool verify, IProgress<Progress> progress, CancellationToken cancel);
        /// <summary>Null when it's safe to unplug, otherwise the reason it isn't.</summary>
        string Eject(UsbDrive d);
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
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetVolumeMountPointW(string root, string vol);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeleteVolumeMountPointW(string root);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetVolumeInformationW(string root, StringBuilder label, int n, out uint serial, out uint max, out uint flags, StringBuilder fs, int m);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool FlushFileBuffers(SafeFileHandle h);

        [StructLayout(LayoutKind.Sequential)] public struct InterfaceData { public int Size; public Guid Class; public int Flags; public IntPtr Reserved; }
        [StructLayout(LayoutKind.Sequential)] public struct DevInfo { public int Size; public Guid Class; public uint Inst; public IntPtr Reserved; }
        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern IntPtr SetupDiGetClassDevsW(ref Guid c, string e, IntPtr w, uint flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr info, ref Guid c, uint i, ref InterfaceData d);
        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref InterfaceData d, IntPtr detail, int size, out int need, ref DevInfo info);
        [DllImport("setupapi.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
        [DllImport("cfgmgr32.dll")]
        public static extern int CM_Get_Parent(out uint parent, uint node, int flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        public static extern int CM_Request_Device_EjectW(uint node, out int veto, StringBuilder name, int len, int flags);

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
        public long MaxBad = 2000; readonly string name;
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
            Log.Info("Opened " + path + (write ? " for writing" : " for reading") + ", " + length + " bytes, sector " + sector + ", " + (locks == null ? 0 : locks.Count) + " volume(s) locked");
            name = path; Alloc();
        }
        RawDisk(RawDisk shared, long length)
        {
            h = shared.h; borrowed = true; name = shared.name; Length = length; SectorSize = shared.SectorSize; Alloc();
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
            Log.Warn("Read error " + e + " on " + name + " at byte " + offset + " (" + n + " bytes)");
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
                    if (BadSectors < 100) Log.Warn("Unreadable sector at byte " + (offset + s) + ", error " + e);
                    if (++BadSectors > MaxBad)
                        throw new CloneException("This USB has too many damaged spots to copy reliably. It's probably failing.");
                }
            }
        }

        public void Write(long offset, byte[] buf, int from, int count)
        {
            for (int at = 0; at < count; )
            {
                int c = Math.Min(Cloner.Chunk, count - at), put;
                int e = Seek(offset + at); if (e != 0) throw Explain(e, true);
                Marshal.Copy(buf, from + at, mem, c);
                if (!Native.WriteFile(h, mem, c, out put, IntPtr.Zero)) { int x = Marshal.GetLastWin32Error(); Log.Warn("Write error " + x + " on " + name + " at byte " + (offset + at) + " (" + c + " bytes)"); throw Explain(x, true); }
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
            h.Dispose(); Log.Info("Closed " + name);
        }

        public static CloneException Explain(int e, bool writing)
        {
            string which = writing ? "target" : "source", why;
            Log.Warn("Windows error " + e + " (" + new Win32Exception(e).Message + ") on the " + which);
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

    public partial class WindowsDrives : IDriveProvider
    {
        readonly int[] buses;
        /// <summary>7 = USB, 12 = SD card. Internal disks are never listed. The tests pass 15, a virtual disk.</summary>
        public WindowsDrives(params int[] buses) { this.buses = buses.Length > 0 ? buses : new[] { 7, 12 }; Native.SetErrorMode(0x8001); }   // no "insert a disk" pop-ups for empty card readers

        class Vol { public string Path; public List<string> Mounts = new List<string>(); public HashSet<int> Disks; }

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

        static List<Vol> Volumes()
        {
            var list = new List<Vol>();
            var sb = new StringBuilder(260);
            IntPtr f = Native.FindFirstVolumeW(sb, sb.Capacity);
            if (f == new IntPtr(-1)) throw new CloneException("Windows couldn't list its drives, so it isn't safe to continue.");
            try
            {
                do
                {
                    var v = new Vol { Path = sb.ToString() };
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

        [ThreadStatic] static StringBuilder seenHere; static StringBuilder seen { get { return seenHere ?? (seenHere = new StringBuilder()); } }
        string lastSeen;

        UsbDrive Query(int n)
        {
            using (var h = Native.Open(@"\\.\PhysicalDrive" + n, 0, 0))
            {
                if (h.IsInvalid) { int e = Marshal.GetLastWin32Error(); if (e != 2) seen.Append("\n  disk " + n + ": can't be opened, error " + e); return null; }
                var d = new byte[1024];
                if (!Native.Ioctl(h, 0x2D1400, d, new byte[12])) { seen.Append("\n  disk " + n + ": no details, error " + Marshal.GetLastWin32Error()); return null; }
                int bus = BitConverter.ToInt32(d, 28);
                if (Array.IndexOf(buses, bus) < 0) { seen.Append("\n  disk " + n + ": " + (Str(d, 12) + " " + Str(d, 16)).Trim() + ", not USB (connection type " + bus + "), left out"); return null; }
                var g = new byte[256];
                if (!Native.Ioctl(h, 0x700A0, g)) { seen.Append("\n  disk " + n + ": " + Str(d, 16) + " has no size, error " + Marshal.GetLastWin32Error() + " (empty card reader?)"); return null; }     // card reader with no card in it
                var u = new UsbDrive
                {
                    Number = n, Removable = d[10] != 0,
                    SectorSize = BitConverter.ToInt32(g, 20), Size = BitConverter.ToInt64(g, 24),
                    Name = (Str(d, 12) + " " + Str(d, 16)).Trim(), Serial = Str(d, 24)
                };
                if (u.Name == "") u.Name = bus == 12 ? "SD card" : "USB drive";
                if (u.SectorSize != 512 && u.SectorSize != 4096) seen.Append("\n  disk " + n + ": " + u.Name + " has unsupported sectors of " + u.SectorSize);
                return u.Size > 0 && (u.SectorSize == 512 || u.SectorSize == 4096) ? u : null;
            }
        }

        public List<UsbDrive> List()
        {
            var sys = DisksOf(Environment.SystemDirectory);
            if (sys.Count == 0) throw new CloneException("StickTwin couldn't tell which disk Windows is on, so it won't list any drives.");
            var vols = Volumes();
            var list = new List<UsbDrive>(); seen.Length = 0;
            for (int n = 0; n < 64; n++)
            {
                if (sys.Contains(n)) continue;                     // never offer the disk Windows runs from
                var u = Query(n);
                if (u == null) continue;
                u.Letters = string.Join(" ", vols.Where(v => v.Disks.Contains(n)).SelectMany(v => v.Mounts)
                    .Where(m => m.Length == 3).Select(m => m.Substring(0, 2)).OrderBy(m => m).ToArray());
                list.Add(u);
                seen.Append("\n  disk " + n + ": " + u.Name + ", " + u.Size + " bytes, sector " + u.SectorSize + ", " + (u.Letters == "" ? "no letter" : u.Letters) + ", " + (u.Removable ? "stick" : "external drive"));
                foreach (var v in vols.Where(v => v.Disks.Contains(n))) seen.Append(Describe(v));
            }
            string now = "Drives (Windows is on disk " + string.Join(", ", sys.Select(x => x.ToString()).ToArray()) + "):" + (seen.Length == 0 ? " none found" : seen.ToString()); seen.Length = 0;
            if (now != lastSeen) { lastSeen = now; Log.Info(now); }
            return list;
        }

        static string Describe(Vol v)
        {
            if (v.Mounts.Count == 0) return "\n      partition with no letter";
            try { var i = new DriveInfo(v.Mounts[0]); return "\n      " + v.Mounts[0] + " " + (i.IsReady ? i.DriveFormat + ", " + i.TotalSize + " bytes, " + i.TotalFreeSpace + " free" : "not readable by Windows"); } catch (Exception e) { return "\n      " + v.Mounts[0] + " " + e.Message; }
        }

        void Recheck(UsbDrive d)
        {
            if (DisksOf(Environment.SystemDirectory).Contains(d.Number) || !d.SameAs(Query(d.Number)))
                throw new CloneException("The drives changed since you picked them. Refresh the list and choose again. Nothing was erased.");
        }

        static SafeFileHandle Lock(string vol, bool write, int tries)
        {
            var h = Native.Open(vol.TrimEnd('\\'), Native.GENERIC_READ | (write ? Native.GENERIC_WRITE : 0), 0);
            if (h.IsInvalid) { Log.Warn("A volume couldn't be opened for locking, error " + Marshal.GetLastWin32Error()); h.Dispose(); return null; }
            int err = 0;
            for (int i = 0; i < tries; i++)
            {
                if (Native.Ioctl(h, 0x90018)) return h;
                err = Marshal.GetLastWin32Error();
                Thread.Sleep(250);
            }
            Log.Warn("A volume couldn't be locked after " + tries + " tries, error " + err); h.Dispose();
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

        // ---- running Windows' own tools
        static string System32(string exe) { return Path.Combine(Environment.SystemDirectory, exe); }
        static int RunTool(string exe, string args, out string output, Dictionary<string, string> env = null, CancellationToken cancel = default(CancellationToken), Action tick = null, string folder = null)
        {
            var i = new System.Diagnostics.ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            if (folder != null) i.WorkingDirectory = folder;
            if (env != null) foreach (var e in env) i.EnvironmentVariables[e.Key] = e.Value;
            Log.Info("Running " + Path.GetFileName(exe) + " " + args + (env == null ? "" : "\nfor " + string.Join(", ", env.Values.ToArray())));
            using (var p = System.Diagnostics.Process.Start(i))
            {
                var o = p.StandardOutput.ReadToEndAsync(); var x = p.StandardError.ReadToEndAsync();
                while (!p.WaitForExit(300))
                {
                    if (tick != null) tick();
                    if (cancel.IsCancellationRequested) { try { p.Kill(); } catch (InvalidOperationException) { } p.WaitForExit(); cancel.ThrowIfCancellationRequested(); }
                }
                output = o.Result + x.Result; Log.Info("Finished with code " + p.ExitCode + (output.Trim() == "" ? "" : ":\n" + Log.Cut(output, 4000))); return p.ExitCode;
            }
        }
        static void DiskPart(params string[] lines)
        {
            string file = Path.Combine(Path.GetTempPath(), "sticktwin-" + Guid.NewGuid().ToString("N") + ".txt"), o;
            try
            {
                File.WriteAllLines(file, lines, Encoding.ASCII); Log.Info("diskpart script: " + string.Join(" | ", lines));
                using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))      // nobody can change it while it runs
                {
                    var now = File.ReadAllLines(file); if (!now.SequenceEqual(lines)) throw new CloneException("The drive couldn't be prepared.");
                    if (RunTool(System32("diskpart.exe"), "/s \"" + file + "\"", out o) != 0)
                        throw new CloneException("Windows couldn't finish preparing the drive. " + (o.Trim().Split('\n').LastOrDefault() ?? "").Trim());
                }
            }
            finally { try { File.Delete(file); } catch (IOException) { } }
        }

        class Piece { public string Path; public List<string> Mounts; public int Number; public long Start; }
        List<Piece> Pieces(UsbDrive d)
        {
            var l = new List<Piece>();
            foreach (var v in Volumes().Where(v => v.Disks.Contains(d.Number)))
                using (var h = Native.Open(v.Path.TrimEnd('\\'), 0, 0))
                {
                    var b = new byte[12]; var x = new byte[8 + 24 * 8]; if (h.IsInvalid) continue;
                    var p = new Piece { Path = v.Path, Mounts = v.Mounts };
                    if (Native.Ioctl(h, 0x2D1080, b)) p.Number = BitConverter.ToInt32(b, 8);
                    if (Native.Ioctl(h, 0x560000, x)) p.Start = BitConverter.ToInt64(x, 16);
                    l.Add(p);
                }
            return l.OrderBy(p => p.Start).ToList();
        }

        public string Folder(UsbDrive d)
        {
            for (int i = 0; i < 40; i++)
            {
                var p = Pieces(d).FirstOrDefault();
                if (p != null)
                {
                    var m = p.Mounts.FirstOrDefault(x => x.Length == 3);
                    if (m == null && i >= 8)
                    {
                        var used = DriveInfo.GetDrives().Select(x => char.ToUpperInvariant(x.Name[0])).ToList();
                        char c = "EFGHIJKLMNOPQRSTUVWXYZ".FirstOrDefault(x => !used.Contains(x));
                        if (c != 0 && Native.SetVolumeMountPointW(c + ":\\", p.Path)) m = c + ":\\";
                    }
                    if (m != null) { try { if (new DriveInfo(m).IsReady) return m; } catch (IOException) { } }
                }
                Thread.Sleep(400);
            }
            Log.Warn("Windows never opened disk " + d.Number + ": " + Pieces(d).Count + " volume(s) seen"); return null;
        }

        public void Format(UsbDrive d, string system, string label)
        {
            Log.Info("Formatting disk " + d.Number + " as " + system); label = Fat32Maker.Label(label); bool huge = d.Size > 0xFFFFFFFFL * d.SectorSize;
            if (huge && system == "FAT32") throw new CloneException("This drive is too big for FAT32. Pick exFAT or NTFS.");
            using (var t = OpenTarget(d))
            {
                Put.Zeros(t, 0, 1 << 20); Put.Zeros(t, (t.Capacity / (1 << 20) - 1) * (1 << 20), 1 << 20);
                if (!huge)
                {
                    // Always starts out as a valid FAT32 drive, so Windows never pops up "you need to format this disk".
                    Fat32Maker.WriteTable(t, (byte)(system == "FAT32" ? 0x0C : 0x07)); Fat32Maker.Format(t, label);
                }
            }
            if (system != "FAT32")
            {
                if (!huge) Folder(d);
                Recheck(d);
                var s = new List<string> { "select disk " + d.Number };
                if (huge) s.AddRange(new[] { "clean", "convert gpt", "create partition primary" }); else s.Add("select partition 1");
                s.Add("format fs=" + (system == "NTFS" ? "ntfs" : "exfat") + " quick" + (label == "" ? "" : " label=\"" + label + "\""));
                DiskPart(s.ToArray());
            }
            Folder(d);
        }

        public void StretchNtfs(UsbDrive d)
        {
            Folder(d); Recheck(d);
            var p = Pieces(d).LastOrDefault(); if (p == null || p.Number < 1) throw new CloneException("Windows hasn't opened the drive.");
            DiskPart("select disk " + d.Number, "select partition " + p.Number, "extend filesystem");
        }

        // ---- Windows install USBs
        class Iso : IDisposable
        {
            readonly string path; bool ours; public string Root; public void Keep() { ours = false; }
            public static string Shell(string cmd, string path)
            {
                string o; RunTool(System32(@"WindowsPowerShell\v1.0\powershell.exe"), "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + cmd + "\"", out o, new Dictionary<string, string> { { "STICKTWIN_ISO", path } });
                return o.Trim();
            }
            public Iso(string path)
            {
                this.path = Path.GetFullPath(path);
                const string get = "$p=$env:STICKTWIN_ISO; ";
                ours = Shell(get + "(Get-DiskImage -ImagePath $p).Attached", this.path) != "True";
                string o = Shell(get + (ours ? "Mount-DiskImage -ImagePath $p -StorageType ISO -Access ReadOnly | Out-Null; " : "") + "for($i=0;$i -lt 20;$i++){$l=(Get-DiskImage -ImagePath $p | Get-Volume).DriveLetter; if($l){break}; Start-Sleep -Milliseconds 300}; 'LETTER='+$l", this.path);
                int k = o.LastIndexOf("LETTER="); if (k < 0 || o.Length < k + 8 || !char.IsLetter(o[k + 7])) { Dispose(); throw new CloneException("Windows couldn't open this ISO. It may be damaged."); }
                Root = o[k + 7] + ":\\";
            }
            public bool IsWindows { get { return File.Exists(Root + @"sources\boot.wim") && Directory.Exists(Root + @"efi\boot") && new[] { "wim", "esd", "swm" }.Any(x => File.Exists(Root + @"sources\install." + x)); } }
            public void Dispose() { if (ours) Shell("Dismount-DiskImage -ImagePath $env:STICKTWIN_ISO | Out-Null", path); }
        }
        public string MountIso(string file) { using (var i = new Iso(file)) { i.Keep(); return i.Root; } }
        public void UnmountIso(string folder)
        {
            if (folder == null || folder.Length < 1 || !char.IsLetter(folder[0])) return;
            if (Iso.Shell("$l=$env:STICKTWIN_ISO; try { Get-Volume -DriveLetter $l -ErrorAction Stop | Get-DiskImage -ErrorAction Stop | Dismount-DiskImage -ErrorAction Stop | Out-Null; 'DONE' } catch { 'NO ' + $_ }", folder.Substring(0, 1)).IndexOf("DONE") < 0)
                throw new CloneException("Windows couldn't unmount " + folder.Substring(0, 2) + ". If it's a real disc, use the drive's own button. Otherwise close anything open on it and try again.");
        }

        public List<UsbPart> Parts(UsbDrive d)
        {
            return Pieces(d).Select((p, n) =>
            {
                string m = p.Mounts.FirstOrDefault(x => x.Length == 3), info = "Partition " + (n + 1) + "  ·  " + (m == null ? "not mounted" : m.Substring(0, 2));
                if (m != null) try { var i = new DriveInfo(m); info += i.IsReady ? "  ·  " + (i.VolumeLabel == "" ? "no name" : i.VolumeLabel) + "  ·  " + i.DriveFormat + "  ·  " + Text.Size(i.TotalSize) : "  ·  Windows can't read it"; } catch (Exception) { }
                return new UsbPart { Path = p.Path, Folder = m, Number = p.Number, Info = info };
            }).ToList();
        }
        public void SetLetter(UsbPart p, char letter)
        {
            string to = char.ToUpperInvariant(letter) + ":\\"; if (p.Folder == to) return;
            if (DriveInfo.GetDrives().Any(x => x.Name.StartsWith(to.Substring(0, 2), StringComparison.OrdinalIgnoreCase))) throw new CloneException("Letter " + to.Substring(0, 2) + " is already taken.");
            string old = p.Folder; if (old != null) RemoveLetter(p);
            if (Native.SetVolumeMountPointW(to, p.Path)) return;
            int e = Marshal.GetLastWin32Error(); Log.Warn("Giving a letter failed, error " + e); if (old != null) Native.SetVolumeMountPointW(old, p.Path);
            throw new CloneException("Windows couldn't mount it: " + new Win32Exception(e).Message);
        }
        public void RemoveLetter(UsbPart p)
        {
            if (p.Folder == null) return;
            var l = Lock(p.Path, true, 8) ?? Lock(p.Path, false, 2); if (l == null) throw new CloneException("Something is using " + p.Folder.Substring(0, 2) + ". Close any files or folders open on it and try again.");
            using (l) { Native.Ioctl(l, 0x90020); if (!Native.DeleteVolumeMountPointW(p.Folder)) throw new CloneException("Windows couldn't unmount it: " + new Win32Exception(Marshal.GetLastWin32Error()).Message); }
        }
        public bool IsWindowsIso(string iso) { using (var i = new Iso(iso)) return i.IsWindows; }

        /// <summary>FAT32 can't hold files of 4 GB or more, so bigger Windows images are split. The tests lower this.</summary>
        internal long SplitOver = 0xFFFFFFFFL; internal int SplitMB = 3800;

        public void MakeWindowsUsb(string iso, UsbDrive d, bool verify, IProgress<Progress> progress, CancellationToken cancel)
        {
            using (var i = new Iso(iso))
            {
                if (!i.IsWindows) throw new CloneException("This isn't a Windows install ISO.");
                var files = Directory.GetFiles(i.Root, "*", SearchOption.AllDirectories).Select(f => new FileInfo(f)).ToList();
                string wim = i.Root + @"sources\install.wim";
                Func<FileInfo, bool> split = f => f.Length > SplitOver && f.FullName.Equals(wim, StringComparison.OrdinalIgnoreCase);
                if (files.Any(f => f.Length > SplitOver && !split(f))) throw new CloneException("This ISO has a file too big for a start-up USB. Nothing was erased.");
                long total = files.Sum(f => f.Length); Log.Info("Windows ISO: " + files.Count + " files, " + total + " bytes. Biggest: " + string.Join(", ", files.OrderByDescending(f => f.Length).Take(3).Select(f => f.Name + " " + f.Length).ToArray()));
                if (total + (total >> 5) + (64L << 20) > d.Size) throw new CloneException("The target USB is too small. This needs about " + Text.Size(total + (total >> 4)) + ". Nothing was erased.");
                if (d.Size > 0xFFFFFFFFL * d.SectorSize) throw new CloneException("Pick a USB smaller than 2 TB for this. Nothing was erased.");
                cancel.ThrowIfCancellationRequested();
                Format(d, "FAT32", "WINDOWS");
                string to = Folder(d); if (to == null) throw new CloneException("Windows didn't open the USB after formatting it. Unplug it, plug it back in and try again.");
                Recheck(d);
                var m = new Meter("Copying Windows setup", progress); long done = 0; var b = new byte[1 << 20];
                foreach (var f in files)
                {
                    string at = Path.Combine(to, f.FullName.Substring(i.Root.Length)); Directory.CreateDirectory(Path.GetDirectoryName(at));
                    if (split(f))
                    {
                        string o; string dir = Path.GetDirectoryName(at); long before = done;
                        int code = RunTool(System32("dism.exe"), "/English /Split-Image /ImageFile:\"" + f.FullName + "\" /SWMFile:\"" + Path.Combine(dir, "install.swm") + "\" /FileSize:" + SplitMB, out o, null, cancel,
                            () => { try { m.Report(before + Math.Min(f.Length, new DirectoryInfo(dir).GetFiles("install*.swm").Sum(x => x.Length)), total); } catch (IOException) { } });
                        if (code != 0) throw new CloneException("Windows couldn't split its big install file for this USB (code " + code + ").");
                        done += f.Length; continue;
                    }
                    using (var s = f.OpenRead()) using (var w = File.Create(at))
                    {
                        int n; while ((n = s.Read(b, 0, b.Length)) > 0) { cancel.ThrowIfCancellationRequested(); w.Write(b, 0, n); done += n; m.Report(done, total); }
                    }
                }
                // Closing the drive writes everything out, and makes the check read the stick instead of memory.
                foreach (var v in Volumes().Where(v => v.Disks.Contains(d.Number)))
                {
                    var l = Lock(v.Path, true, 20); if (l == null) { using (var h = Native.Open(v.Path.TrimEnd('\\'), Native.GENERIC_READ | Native.GENERIC_WRITE, 0)) if (!Native.FlushFileBuffers(h)) throw new CloneException("The USB didn't finish writing. Try again."); continue; }
                    Native.Ioctl(l, 0x90020); l.Dispose();
                }
                if (!verify) return;
                to = Folder(d) ?? to; m = new Meter("Checking the copy", progress); done = 0; var c = new byte[b.Length];
                foreach (var f in files)
                {
                    if (!split(f))
                        using (var s = f.OpenRead()) using (var w = File.OpenRead(Path.Combine(to, f.FullName.Substring(i.Root.Length))))
                        {
                            if (s.Length != w.Length) throw new CloneException("The copy doesn't match the ISO (" + f.Name + "). Don't rely on this USB.");
                            for (long k = 0; k < s.Length; k += b.Length)
                            {
                                cancel.ThrowIfCancellationRequested(); int n = Streams.Fill(s, b, b.Length); if (Streams.Fill(w, c, c.Length) != n) throw new CloneException("The copy doesn't match the ISO (" + f.Name + ").");
                                for (int q = 0; q < n; q++) if (b[q] != c[q]) throw new CloneException("The copy doesn't match the ISO (" + f.Name + "). Don't rely on this USB.");
                                m.Report(done + k + n, total);
                            }
                        }
                    done += f.Length;
                }
            }
        }

        // ---- safe eject
        internal static uint DeviceNode(int number)
        {
            var disk = new Guid("53f56307-b6bf-11d0-94f2-00a0c91efb8b");
            IntPtr set = Native.SetupDiGetClassDevsW(ref disk, null, IntPtr.Zero, 0x12); if (set == new IntPtr(-1)) return 0;
            try
            {
                for (uint i = 0; ; i++)
                {
                    var f = new Native.InterfaceData(); f.Size = Marshal.SizeOf(typeof(Native.InterfaceData));
                    if (!Native.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref disk, i, ref f)) return 0;
                    var v = new Native.DevInfo(); v.Size = Marshal.SizeOf(typeof(Native.DevInfo)); int need;
                    IntPtr m = Marshal.AllocHGlobal(4096);
                    try
                    {
                        Marshal.WriteInt32(m, IntPtr.Size == 8 ? 8 : 6);
                        if (!Native.SetupDiGetDeviceInterfaceDetailW(set, ref f, m, 4096, out need, ref v)) continue;
                        using (var h = Native.Open(Marshal.PtrToStringUni(new IntPtr(m.ToInt64() + 4)), 0, 0))
                        { var b = new byte[12]; if (!h.IsInvalid && Native.Ioctl(h, 0x2D1080, b) && BitConverter.ToInt32(b, 0) == 7 && BitConverter.ToInt32(b, 4) == number) return v.Inst; }
                    }
                    finally { Marshal.FreeHGlobal(m); }
                }
            }
            finally { Native.SetupDiDestroyDeviceInfoList(set); }
        }

        public string Eject(UsbDrive d)
        {
            Recheck(d);
            uint node = DeviceNode(d.Number), up; Log.Info("Ejecting disk " + d.Number + ", node " + node); if (node == 0 || Native.CM_Get_Parent(out up, node, 0) != 0) return "Windows couldn't find the drive to eject it.";
            for (int i = 0; i < 6; i++)
            {
                int veto; var name = new StringBuilder(260);
                int cr = Native.CM_Request_Device_EjectW(up, out veto, name, 260, 0); if (cr == 0 && veto == 0) return null;
                Log.Warn("Eject refused: code " + cr + ", reason " + veto);
                Thread.Sleep(500);
            }
            return "Something is still using it. Close any open files or folders on it and try again.";
        }
    }
}
