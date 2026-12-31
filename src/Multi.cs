// Several systems on one USB. The boot menu is Ventoy (www.ventoy.net, GPLv3), downloaded unchanged from its official release:
// it's set up on the stick once, and after that every ISO copied onto the stick shows up in the menu.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace StickTwin
{
    public class MultiInfo { public string Folder; public long Free, Size; public List<FileInfo> Systems = new List<FileInfo>(); }

    public static class Multi
    {
        // Pinned on purpose: this program runs with administrator rights, so only this exact, checked file is ever used.
        public const string Version = "1.1.18", Sha256 = "082c478e8c432e1ac653899fcf50e3a4077a2851bc6112b5ddd30545962164a9";
        public const string Url = "https://github.com/ventoy/Ventoy/releases/download/v" + Version + "/ventoy-" + Version + "-windows.zip";
        static readonly string[] kinds = { ".iso", ".wim", ".img", ".vhd", ".vhdx", ".efi" };

        public static List<FileInfo> Systems(string folder) { return new DirectoryInfo(folder).GetFiles().Where(f => kinds.Contains(f.Extension.ToLowerInvariant())).OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList(); }
        /// <summary>The menu can trip over spaces and accents, so those are swapped out.</summary>
        public static string SafeName(string file)
        {
            string x = Path.GetExtension(file), n = Regex.Replace(Path.GetFileNameWithoutExtension(file), @"[^A-Za-z0-9._+-]+", "_").Trim('_', '.'); return (n == "" ? "system" : n) + x.ToLowerInvariant();
        }

        /// <summary>Unpacks the checked tool into a folder that only administrators can change.</summary>
        internal static string Unpack(IProgress<Progress> progress, CancellationToken cancel)
        {
            progress.Report(new Progress { Phase = "Getting the boot menu" }); byte[] zip = Catalog.Bytes(Url, 60 << 20, cancel);
            using (var sha = new SHA256CryptoServiceProvider())
                if (!BitConverter.ToString(sha.ComputeHash(zip)).Replace("-", "").Equals(Sha256, StringComparison.OrdinalIgnoreCase)) throw new CloneException("The boot menu download doesn't match its official fingerprint, so it wasn't used. Nothing was erased.");
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "StickTwin-" + Guid.NewGuid().ToString("N"));
            var rules = new DirectorySecurity(); rules.SetAccessRuleProtection(true, false);
            foreach (var who in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
                rules.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(who, null), FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            Directory.CreateDirectory(dir, rules); string root = dir + Path.DirectorySeparatorChar;
            using (var a = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read))
                foreach (var e in a.Entries.Where(e => e.Name != ""))
                {
                    string to = Path.GetFullPath(Path.Combine(dir, e.FullName)); if (!to.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(to)); using (var s = e.Open()) using (var o = File.Create(to)) s.CopyTo(o);
                }
            return dir;
        }
    }

    public partial class WindowsDrives
    {
        static string LabelOf(string volume)
        {
            var b = new StringBuilder(64); uint a, c, d; return Native.GetVolumeInformationW(volume, b, b.Capacity, out a, out c, out d, null, 0) ? b.ToString() : "";
        }

        /// <summary>Null when the USB has no boot menu yet.</summary>
        public MultiInfo Multiboot(UsbDrive d)
        {
            var p = Pieces(d); if (p.Count < 2 || !p.Skip(1).Any(x => LabelOf(x.Path) == "VTOYEFI")) return null;
            string f = Folder(d); if (f == null) return null; var i = new DriveInfo(f);
            return new MultiInfo { Folder = f, Free = i.AvailableFreeSpace, Size = i.TotalSize, Systems = Multi.Systems(f) };
        }

        /// <summary>Puts the boot menu on a USB (erasing it), or with <paramref name="update"/> refreshes the menu and keeps the systems.</summary>
        public void SetUpMultiboot(UsbDrive d, bool update, IProgress<Progress> progress, CancellationToken cancel)
        {
            string dir = Multi.Unpack(progress, cancel);
            try
            {
                string exe = Directory.GetFiles(dir, "Ventoy2Disk.exe", SearchOption.AllDirectories).OrderBy(x => x.Length).FirstOrDefault(); if (exe == null) throw new CloneException("The boot menu download is missing its installer. Nothing was erased.");
                string at = Path.GetDirectoryName(exe), done = Path.Combine(at, "cli_done.txt"), o; using (OpenTarget(d)) { }     // stops here if anything on it is in use
                Folder(d); cancel.ThrowIfCancellationRequested(); Recheck(d);
                progress.Report(new Progress { Phase = update ? "Updating the boot menu" : "Setting up the boot menu" });
                // The connection type was already checked, so the tool's own USB check is skipped (it turns SD cards away).
                RunTool(exe, "VTOYCLI " + (update ? "/U" : "/I") + " /PhyDrive:" + d.Number + " /NOUSBCheck" + (update ? "" : " /FS:exFAT" + (d.Size > 0xFFFFFFFFL * d.SectorSize ? " /GPT" : "")), out o, null, default(CancellationToken),
                    () => { try { int n; if (int.TryParse(File.ReadAllText(Path.Combine(at, "cli_percent.txt")).Trim(), out n)) progress.Report(new Progress { Phase = "Setting up the boot menu", Done = n, Total = 100 }); } catch (IOException) { } }, at);
                string ok = File.Exists(done) ? File.ReadAllText(done).Trim() : "missing", log = Path.Combine(at, "cli_log.txt");
                if (ok != "0") { try { Log.Warn("Boot menu setup said " + ok + "\n" + Log.Cut(File.ReadAllText(log), 8000)); } catch (IOException) { } throw new CloneException("The boot menu couldn't be put on this USB. Close anything using it, plug it in again and retry."); }
            }
            finally { for (int i = 0; i < 5; i++) try { Directory.Delete(dir, true); break; } catch (Exception) { Thread.Sleep(300); } }
            for (int i = 0; i < 20; i++) { if (Multiboot(d) != null) return; Thread.Sleep(500); }
            throw new CloneException("The boot menu was written, but Windows hasn't opened the USB. Unplug it, plug it back in and try again.");
        }

        /// <summary>Copies one system onto the stick, then reads it back from the stick itself.</summary>
        public void AddSystem(UsbDrive d, string file, bool verify, IProgress<Progress> progress, CancellationToken cancel)
        {
            var m = Multiboot(d); if (m == null) throw new CloneException("This USB has no boot menu yet."); var f = new FileInfo(file); string name = Multi.SafeName(f.Name), to = Path.Combine(m.Folder, name), part = to + ".partial";
            var same = m.Systems.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); if (same != null && same.Length == f.Length) { Log.Info(name + " is already on the USB"); return; }
            if (f.Length + (8 << 20) > m.Free + (same == null ? 0 : same.Length)) throw new CloneException(name + " needs " + Text.Size(f.Length) + ", but the USB only has " + Text.Size(m.Free) + " free.");
            if (same != null) same.Delete();
            bool ok = false; byte[] want; var b = new byte[1 << 20];
            try
            {
                using (var sha = new SHA256CryptoServiceProvider())
                {
                    var t = new Meter("Copying " + name, progress); long done = 0;
                    using (var s = f.OpenRead()) using (var w = new FileStream(part, FileMode.Create, FileAccess.Write))
                    {
                        int n; while ((n = s.Read(b, 0, b.Length)) > 0) { cancel.ThrowIfCancellationRequested(); w.Write(b, 0, n); sha.TransformBlock(b, 0, n, null, 0); done += n; t.Report(done, f.Length); }
                        w.Flush(true);
                    }
                    sha.TransformFinalBlock(b, 0, 0); want = sha.Hash;
                }
                if (verify)
                {
                    LetGo(d); string now = Folder(d); if (now == null) throw new CloneException("Windows lost the USB while checking it. Plug it in again and retry."); part = Path.Combine(now, name + ".partial"); to = Path.Combine(now, name);
                    var t = new Meter("Checking " + name, progress); long done = 0;
                    using (var sha = new SHA256CryptoServiceProvider()) using (var s = File.OpenRead(part))
                    {
                        int n; while ((n = s.Read(b, 0, b.Length)) > 0) { cancel.ThrowIfCancellationRequested(); sha.TransformBlock(b, 0, n, null, 0); done += n; t.Report(done, f.Length); }
                        sha.TransformFinalBlock(b, 0, 0); if (!sha.Hash.SequenceEqual(want)) throw new CloneException(name + " doesn't match after copying. This USB may be failing, so run a health test.");
                    }
                }
                File.Move(part, to); ok = true;
            }
            finally { if (!ok) try { File.Delete(part); } catch (Exception) { } }
        }

        /// <summary>Makes Windows write everything out and forget what it remembers, so a check reads the stick and not memory.</summary>
        void LetGo(UsbDrive d)
        {
            foreach (var v in Volumes().Where(v => v.Disks.Contains(d.Number)))
            {
                var l = Lock(v.Path, true, 12); if (l == null) continue; Native.Ioctl(l, 0x90020); l.Dispose();
            }
        }
    }
}
