// The Uninstall page: lists installed programs, runs their own uninstallers, and can force out ones that won't leave.
// Folders are only ever deleted after passing SafeToDelete, and registry keys are saved to a backup first.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace StickTwin
{
    public class InstalledApp
    {
        public string Name, Version = "", Publisher = "", Uninstall = "", Quiet = "", Location = "", Key, Code; public RegistryHive Hive; public RegistryView View;
        public bool IsEdge { get { return Name.Equals("Microsoft Edge", StringComparison.OrdinalIgnoreCase); } }
        /// <summary>Parts of Windows that other programs need.</summary>
        public bool Shielded { get { return Name.IndexOf("webview2", StringComparison.OrdinalIgnoreCase) >= 0 || Name.Equals("Microsoft Edge Update", StringComparison.OrdinalIgnoreCase); } }
        public string RegPath { get { return (Hive == RegistryHive.CurrentUser ? "HKCU" : "HKLM") + "\\" + Key; } }
        public bool Exists { get { using (var b = RegistryKey.OpenBaseKey(Hive, View)) using (var k = b.OpenSubKey(Key)) return k != null; } }
    }

    public class RemovePlan { public string Folder, How = ""; public int Files; public long Size; public List<string> Shortcuts = new List<string>(), Others = new List<string>(); public string Blocked; }

    public static class Uninstaller
    {
        const string Base = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

        public static List<InstalledApp> List()
        {
            var all = new List<InstalledApp>();
            foreach (var w in new[] { new { h = RegistryHive.LocalMachine, v = RegistryView.Registry64 }, new { h = RegistryHive.LocalMachine, v = RegistryView.Registry32 }, new { h = RegistryHive.CurrentUser, v = RegistryView.Registry64 } })
                try
                {
                    using (var b = RegistryKey.OpenBaseKey(w.h, w.v)) using (var root = b.OpenSubKey(Base))
                    {
                        if (root == null) continue;
                        foreach (var n in root.GetSubKeyNames())
                            using (var k = root.OpenSubKey(n))
                            {
                                if (k == null) continue; Func<string, string> s = x => (k.GetValue(x) as string ?? "").Trim(); string name = s("DisplayName"); if (name == "" || name == "StickTwin" || (k.GetValue("SystemComponent") as int?) == 1 || s("ParentKeyName") != "") continue;
                                var a = new InstalledApp { Name = name, Version = s("DisplayVersion"), Publisher = s("Publisher"), Uninstall = s("UninstallString"), Quiet = s("QuietUninstallString"), Location = s("InstallLocation").Trim(new[] { '"' }), Hive = w.h, View = w.v, Key = Base + "\\" + n };
                                if (Regex.IsMatch(n, @"^\{[0-9A-Fa-f-]{36}\}$") && ((k.GetValue("WindowsInstaller") as int?) == 1 || a.Uninstall.IndexOf("msiexec", StringComparison.OrdinalIgnoreCase) >= 0)) a.Code = n;
                                if (!all.Any(x => x.Name == a.Name && x.Version == a.Version && x.Uninstall == a.Uninstall && x.Key == a.Key)) all.Add(a);
                            }
                    }
                }
                catch (Exception e) { Log.Error("Couldn't read the list of programs", e); }
            return all.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        // ---------------------------------------------------------------- what may be deleted
        static string Env(Environment.SpecialFolder f) { return Norm(Environment.GetFolderPath(f)); }
        static string Norm(string p) { try { return string.IsNullOrEmpty(p) ? "" : Path.GetFullPath(p).TrimEnd(new[] { '\\' }).ToLowerInvariant(); } catch (Exception) { return ""; } }
        static readonly string[] top = { "windows", "users", "program files", "program files (x86)", "programdata", "$recycle.bin", "system volume information", "recovery", "perflogs", "documents and settings", "msocache", "boot", "efi", "windows.old", "$windows.~bt", "$winreagent" };

        /// <summary>Null when a folder is one program's own, otherwise why it must be left alone.</summary>
        public static string WhyNot(string path) { return WhyNot(path, Env(Environment.SpecialFolder.Windows), Env(Environment.SpecialFolder.UserProfile)); }
        public static string WhyNot(string path, string windows, string user)
        {
            path = (path ?? "").Trim().Replace('/', '\\'); if (path == "") return "there's no folder";
            if (!Regex.IsMatch(path, @"^[A-Za-z]:\\")) return "it isn't a normal folder on a drive";
            var seg = path.Substring(3).TrimEnd(new[] { '\\' }).ToLowerInvariant().Split(new[] { '\\' });
            if (seg.Length == 1 && seg[0] == "") return "it's a whole drive";
            if (seg.Any(s => s == "" || s.EndsWith(".") || s.EndsWith(" ") || s.IndexOfAny(new[] { ':', '*', '?', '"', '<', '>', '|' }) >= 0 || Regex.IsMatch(s, @"~\d"))) return "its name is unusual";
            if (seg.Length == 1 && top.Contains(seg[0])) return "it's a Windows folder";
            string p = path.Substring(0, 2).ToLowerInvariant() + "\\" + string.Join("\\", seg); windows = (windows ?? "").TrimEnd(new[] { '\\' }).ToLowerInvariant(); user = (user ?? "").TrimEnd(new[] { '\\' }).ToLowerInvariant();
            if (seg[0] == "windows" || windows != "" && (p == windows || p.StartsWith(windows + "\\"))) return "it's inside Windows"; if (seg.Contains("windowsapps")) return "it belongs to the Microsoft Store";
            if (top.Contains(seg[0]) && seg[0] != "users" && !seg[0].StartsWith("program")) return "it's inside a Windows folder";
            if (seg[0].StartsWith("program files") && seg.Length == 2 && new[] { "common files", "microsoft", "windowsapps", "windows nt", "internet explorer", "windows defender", "windowspowershell", "windows security", "windows mail", "windows media player", "windows photo viewer", "windows sidebar", "modifiablewindowsapps", "dotnet", "reference assemblies", "msbuild" }.Contains(seg[1])) return "other programs share it";
            if (seg[0].StartsWith("program files") && seg.Length == 3 && seg[1] == "common files" && (seg[2] == "microsoft shared" || seg[2] == "system" || seg[2] == "services")) return "other programs share it";
            if (seg[0] == "programdata" && seg.Length == 2 && new[] { "microsoft", "packages", "package cache", "ssh" }.Contains(seg[1])) return "other programs share it";
            string home = seg[0] == "users" ? p.Substring(0, 3) + "users" : ""; if (home != "" && seg.Length == 2) return "it's a person's whole folder";
            if (user != "" && (p == user || (user + "\\").StartsWith(p + "\\"))) return "it's your whole folder";
            string rest = home != "" ? string.Join("\\", seg.Skip(2).ToArray()) : user != "" && p.StartsWith(user + "\\") ? p.Substring(user.Length + 1) : null;
            if (rest != null && new[] { "appdata", @"appdata\local", @"appdata\roaming", @"appdata\locallow", @"appdata\local\programs", @"appdata\local\microsoft", @"appdata\roaming\microsoft", @"appdata\local\temp", @"appdata\local\packages", "desktop", "documents", "downloads", "pictures", "music", "videos", "onedrive", "saved games", "contacts", "favorites", "links" }.Contains(rest)) return "your own files are in it";
            return null;
        }
        public static bool SafeToDelete(string path)
        {
            if (WhyNot(path) != null) return false;
            // A folder that is really a link somewhere else is left alone, all the way up.
            try { for (var d = new DirectoryInfo(path); d != null && d.Parent != null; d = d.Parent) if (d.Exists && (d.Attributes & FileAttributes.ReparsePoint) != 0) return false; } catch (Exception) { return false; }
            string mine = Norm(Path.GetDirectoryName(Process.GetCurrentProcess().MainModule.FileName)), p = Norm(path); return !(mine + "\\").StartsWith(p + "\\");
        }

        // ---------------------------------------------------------------- commands
        /// <summary>Splits a saved command into the program and the rest, putting right the common mistake of spaces without quotes.</summary>
        public static string[] Split(string cmd, Func<string, bool> exists = null)
        {
            exists = exists ?? File.Exists; cmd = Environment.ExpandEnvironmentVariables((cmd ?? "").Trim()); if (cmd == "") return null;
            if (cmd[0] == '"') { int q = cmd.IndexOf('"', 1); return q < 0 ? null : new[] { cmd.Substring(1, q - 1), cmd.Substring(q + 1).Trim() }; }
            for (int i = cmd.IndexOf(' '); i > 0; i = cmd.IndexOf(' ', i + 1)) { string a = cmd.Substring(0, i); if (exists(a)) return new[] { a, cmd.Substring(i + 1).Trim() }; if (exists(a + ".exe")) return new[] { a + ".exe", cmd.Substring(i + 1).Trim() }; }
            if (exists(cmd)) return new[] { cmd, "" }; var m = Regex.Match(cmd, @"^(.*?\.exe)(?:\s+(.*))?$", RegexOptions.IgnoreCase); if (m.Success) return new[] { m.Groups[1].Value, m.Groups[2].Value };
            int s = cmd.IndexOf(' '); return s < 0 ? new[] { cmd, "" } : new[] { cmd.Substring(0, s), cmd.Substring(s + 1).Trim() };
        }

        static string Sys(string exe) { return Path.Combine(Environment.SystemDirectory, exe); }
        static int Run(string exe, string args, CancellationToken c, int seconds = 0, bool show = false)
        {
            Log.Info("Running " + exe + " " + args);
            using (var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = !show, WorkingDirectory = Environment.SystemDirectory }))
            {
                var t = Stopwatch.StartNew(); while (!p.WaitForExit(250)) { c.ThrowIfCancellationRequested(); if (seconds > 0 && t.Elapsed.TotalSeconds > seconds) { Log.Warn("It was still running after " + seconds + " s"); return -1; } }
                Log.Info("Finished with code " + p.ExitCode); return p.ExitCode;
            }
        }

        /// <summary>Uninstallers often start a copy of themselves and close, so this waits until the program is off the list or things go quiet.</summary>
        static bool WaitGone(InstalledApp a, CancellationToken c, int seconds)
        {
            for (int i = 0; i < seconds * 2; i++)
            {
                if (!a.Exists) return true; if (c.WaitHandle.WaitOne(500)) c.ThrowIfCancellationRequested();
                if (i > 6 && !Process.GetProcesses().Any(p => { try { return Regex.IsMatch(p.ProcessName, @"^(au_|un_|uninst|unins\d|_iu14d2n|msiexec$)", RegexOptions.IgnoreCase) && (DateTime.Now - p.StartTime).TotalMinutes < 30 && p.SessionId == Process.GetCurrentProcess().SessionId; } catch (Exception) { return false; } finally { p.Dispose(); } })) break;
            }
            return !a.Exists;
        }

        /// <summary>The normal way: the program's own uninstaller, with its window.</summary>
        public static Outcome Normal(InstalledApp a, IProgress<Progress> pr, CancellationToken c)
        {
            if (a.IsEdge) return Edge(a, pr, c);
            pr.Report(new Progress { Phase = "Waiting for " + a.Name + "'s own uninstaller" }); int code;
            if (a.Code != null) code = Run(Sys("msiexec.exe"), "/x " + a.Code, c, 0, true);
            else
            {
                var s = Split(a.Uninstall); if (s == null || !File.Exists(s[0]) && !s[0].Equals("rundll32.exe", StringComparison.OrdinalIgnoreCase) && Path.IsPathRooted(s[0])) return new Outcome { Ok = false, Head = a.Name + "'s uninstaller is missing", More = "Use Force remove instead." };
                code = Run(s[0], s[1], c, 0, true);
            }
            if (WaitGone(a, c, 600)) return new Outcome { Head = a.Name + " was uninstalled", More = code == 3010 ? "Restart the PC to finish." : "" };
            return new Outcome { Ok = false, Head = a.Name + " is still installed", More = "Its uninstaller was closed or didn't finish. Try again, or use Force remove." };
        }

        // ---------------------------------------------------------------- force
        public static RemovePlan Plan(InstalledApp a, List<InstalledApp> all)
        {
            var p = new RemovePlan(); if (a.Shielded) { p.Blocked = a.Name + " is part of Windows and other programs need it, so it can't be forced out."; return p; }
            string f = a.Location.TrimEnd(new[] { '\\' }); p.How = "the folder it says it's in";
            if (f == "" || !Directory.Exists(f))
            {
                f = ""; var s = Split(a.Uninstall) ?? Split(a.Quiet); string file = s == null ? "" : Path.GetFileNameWithoutExtension(s[0]).ToLowerInvariant();
                if (s != null && a.Code == null && Path.IsPathRooted(s[0]) && new[] { "unins", "uninst", "remove", "unwise" }.Any(x => file.Contains(x))) { f = Path.GetDirectoryName(s[0]); p.How = "worked out from where its uninstaller sits"; }
            }
            if (f != "" && Directory.Exists(f) && SafeToDelete(f))
            {
                p.Folder = Path.GetFullPath(f); try { foreach (var x in Files(p.Folder)) { p.Files++; p.Size += x.Length; } } catch (Exception e) { Log.Error("Couldn't measure " + f, e); }
                string inside = Norm(p.Folder) + "\\"; p.Others = all.Where(o => o.RegPath != a.RegPath && o.Name != a.Name && (Norm(o.Location) + "\\").StartsWith(inside)).Select(o => o.Name).Distinct().ToList(); p.Shortcuts = Shortcuts(p.Folder);
            }
            else if (f != "") Log.Info("Leaving the folder alone: " + f + " (" + (WhyNot(f) ?? "it's a link or it isn't there") + ")");
            return p;
        }
        static IEnumerable<FileInfo> Files(string dir)
        {
            var q = new Stack<DirectoryInfo>(); q.Push(new DirectoryInfo(dir));
            while (q.Count > 0) { var d = q.Pop(); FileSystemInfo[] l; try { l = d.GetFileSystemInfos(); } catch (UnauthorizedAccessException) { continue; } catch (IOException) { continue; } foreach (var x in l) { var s = x as DirectoryInfo; if (s == null) yield return (FileInfo)x; else if ((s.Attributes & FileAttributes.ReparsePoint) == 0) q.Push(s); } }
        }
        static bool Has(byte[] b, byte[] what)
        {
            for (int i = 0; i + what.Length <= b.Length; i++) { int k = 0; while (k < what.Length) { int x = b[i + k], y = what[k]; if (x >= 'A' && x <= 'Z') x += 32; if (x != y) break; k++; } if (k == what.Length) return true; } return false;
        }
        /// <summary>Start menu and desktop shortcuts that point into a folder.</summary>
        static List<string> Shortcuts(string folder)
        {
            string want = folder.ToLowerInvariant() + "\\"; var ansi = Encoding.Default.GetBytes(want); var wide = Encoding.Unicode.GetBytes(want); var l = new List<string>();
            foreach (var f in new[] { Environment.SpecialFolder.CommonPrograms, Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonDesktopDirectory, Environment.SpecialFolder.DesktopDirectory })
            {
                string d = Environment.GetFolderPath(f); if (d == "" || !Directory.Exists(d)) continue;
                try { foreach (var x in Files(d).Where(x => x.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) && x.Length < 1 << 20)) { var b = File.ReadAllBytes(x.FullName); if (Has(b, ansi) || Has(b, wide)) l.Add(x.FullName); } } catch (Exception e) { Log.Error("Looking for shortcuts in " + d, e); }
            }
            return l.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        public static string Backups { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "StickTwin uninstall backups"); } }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool QueryFullProcessImageNameW(IntPtr h, int flags, StringBuilder name, ref int n);
        static void StopInside(string folder)
        {
            string inside = Norm(folder) + "\\"; int me = Process.GetCurrentProcess().Id;
            foreach (var p in Process.GetProcesses())
                using (p) try
                {
                    if (p.Id == me || p.Id <= 4) continue; var s = new StringBuilder(1024); int n = s.Capacity; if (!QueryFullProcessImageNameW(p.Handle, 0, s, ref n) || !(Norm(s.ToString())).StartsWith(inside)) continue;
                    Log.Info("Stopping " + s); p.Kill(); p.WaitForExit(5000);
                }
                catch (Exception) { }       // already gone, or belongs to Windows
        }
        static void Delete(string dir, List<string> left)
        {
            var d = new DirectoryInfo(dir); if (!d.Exists) return; if ((d.Attributes & FileAttributes.ReparsePoint) != 0) { try { d.Delete(); } catch (Exception) { left.Add(dir); } return; }     // removes a link, not what it points to
            FileSystemInfo[] l; try { l = d.GetFileSystemInfos(); } catch (Exception) { left.Add(dir); return; }
            foreach (var x in l) { if (x is DirectoryInfo) { Delete(x.FullName, left); continue; } try { if ((x.Attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System)) != 0) x.Attributes = FileAttributes.Normal; x.Delete(); } catch (Exception) { left.Add(x.FullName); } }
            try { d.Attributes = FileAttributes.Directory; d.Delete(); } catch (Exception) { if (left.Count == 0) left.Add(dir); }
        }

        /// <summary>Own uninstaller first, then whatever it leaves behind: running parts, folder, shortcuts and the list entry.</summary>
        public static Outcome Force(InstalledApp a, RemovePlan p, IProgress<Progress> pr, CancellationToken c)
        {
            if (p.Blocked != null) throw new CloneException(p.Blocked); if (a.IsEdge) return Edge(a, pr, c);
            pr.Report(new Progress { Phase = "Saving a backup of its settings" }); string dir = Path.Combine(Backups, Extractor.SafeName(a.Name) + " " + DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss")); Directory.CreateDirectory(dir); string reg = Path.Combine(dir, "restore.reg");
            if (Run(Sys("reg.exe"), "export \"" + a.RegPath + "\" \"" + reg + "\" /y" + (a.View == RegistryView.Registry32 ? " /reg:32" : " /reg:64"), c, 60) != 0 || !File.Exists(reg)) throw new CloneException("The backup couldn't be made, so nothing was removed.");
            pr.Report(new Progress { Phase = "Trying " + a.Name + "'s own uninstaller" });
            try
            {
                if (a.Code != null) { Run(Sys("msiexec.exe"), "/x " + a.Code + " /qn /norestart", c, 600); WaitGone(a, c, 20); }
                else { var s = Split(a.Quiet); if (s != null && File.Exists(s[0])) { Run(s[0], s[1], c, 300); WaitGone(a, c, 60); } else Log.Info("It has no quiet uninstaller, so that step is skipped"); }
            }
            catch (OperationCanceledException) { throw; } catch (Exception e) { Log.Error("Its own uninstaller didn't work", e); }
            c.ThrowIfCancellationRequested(); var left = new List<string>(); int cuts = 0;
            if (p.Folder != null && Directory.Exists(p.Folder))
            {
                pr.Report(new Progress { Phase = "Removing its files" });
                for (int i = 0; i < 4; i++) { if (!SafeToDelete(p.Folder)) throw new CloneException("The folder changed while it was being removed, so StickTwin stopped."); StopInside(p.Folder); left.Clear(); Delete(p.Folder, left); if (left.Count == 0) break; Thread.Sleep(700); }
            }
            foreach (var s in p.Shortcuts) try { if (File.Exists(s)) { File.Delete(s); cuts++; } } catch (Exception e) { Log.Error("Couldn't remove " + s, e); }
            if (a.Exists) try { using (var b = RegistryKey.OpenBaseKey(a.Hive, a.View)) b.DeleteSubKeyTree(a.Key, false); } catch (Exception e) { Log.Error("Couldn't take it off the list", e); return new Outcome { Ok = false, Head = a.Name + " couldn't be taken off the list", More = e.Message }; }
            foreach (var x in left.Take(40)) Log.Warn("Left behind: " + x);
            if (left.Count > 0) return new Outcome { Ok = false, Head = a.Name + " is off the list, but some files are in use", More = left.Count + " files are left in " + p.Folder + ". Restart the PC, then delete that folder." };
            return new Outcome { Head = a.Name + " was removed", More = (p.Folder == null ? "No folder of its own was found, so look for leftovers yourself." : "Its files" + (cuts > 0 ? " and " + cuts + (cuts == 1 ? " shortcut" : " shortcuts") : "") + " are gone.") + " A backup of its registry entry was kept." };
        }

        // ---------------------------------------------------------------- Microsoft Edge
        /// <summary>Windows decides by region whether Edge may be uninstalled. This turns that on, runs Edge's own uninstaller, and puts the file back.</summary>
        static Outcome Edge(InstalledApp a, IProgress<Progress> pr, CancellationToken c)
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application"), rules = Sys("IntegratedServicesRegionPolicySet.json");
            var setup = !Directory.Exists(root) ? null : Directory.GetDirectories(root).Select(d => { Version v; return new { d, v = Version.TryParse(Path.GetFileName(d), out v) ? v : null }; }).Where(x => x.v != null && File.Exists(Path.Combine(x.d, @"Installer\setup.exe"))).OrderByDescending(x => x.v).Select(x => Path.Combine(x.d, @"Installer\setup.exe")).FirstOrDefault();
            if (setup == null) throw new CloneException("Edge's own uninstaller wasn't found, so nothing was changed.");
            string dir = Path.Combine(Backups, "Microsoft Edge " + DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss")); Directory.CreateDirectory(dir); string acl = Path.Combine(dir, "permissions.txt"), copy = Path.Combine(dir, Path.GetFileName(rules)); bool changed = false; int code;
            pr.Report(new Progress { Phase = "Closing Edge" }); foreach (var p in Process.GetProcessesByName("msedge")) using (p) try { p.Kill(); p.WaitForExit(4000); } catch (Exception) { }
            try
            {
                if (File.Exists(rules))
                {
                    File.Copy(rules, copy, true); string was = File.ReadAllText(copy), now = AllowEdge(was);
                    if (now != null && now != was)
                    {
                        pr.Report(new Progress { Phase = "Allowing Edge to be uninstalled" }); if (Run(Sys("icacls.exe"), "\"" + rules + "\" /save \"" + acl + "\"", c, 60) != 0) throw new CloneException("The Windows file that protects Edge couldn't be backed up, so nothing was changed.");
                        changed = true; Run(Sys("takeown.exe"), "/f \"" + rules + "\" /a", c, 60); Run(Sys("icacls.exe"), "\"" + rules + "\" /grant *S-1-5-32-544:F", c, 60); File.WriteAllText(rules, now, new UTF8Encoding(false));
                    }
                }
                pr.Report(new Progress { Phase = "Uninstalling Edge" }); code = Run(setup, "--uninstall --msedge --channel=stable --system-level --verbose-logging --force-uninstall", default(CancellationToken), 600);
                for (int i = 0; i < 20 && File.Exists(Path.Combine(root, "msedge.exe")); i++) Thread.Sleep(500);
            }
            finally
            {
                if (changed)
                {
                    try { File.WriteAllBytes(rules, File.ReadAllBytes(copy)); } catch (Exception e) { Log.Error("Couldn't put the Windows file back", e); }
                    Run(Sys("icacls.exe"), "\"" + rules + "\" /setowner \"NT SERVICE\\TrustedInstaller\"", default(CancellationToken), 60); Run(Sys("icacls.exe"), "\"" + Environment.SystemDirectory + "\" /restore \"" + acl + "\"", default(CancellationToken), 60);
                }
            }
            bool gone = !File.Exists(Path.Combine(root, "msedge.exe")); if (gone) return new Outcome { Head = "Microsoft Edge was removed", More = "Windows Update may bring it back later." };
            return new Outcome { Ok = false, Head = "Edge wouldn't uninstall", More = code == 532 ? "It's waiting for a restart. Restart the PC and try again." : "Edge's uninstaller stopped with code " + code + ". Its files were left alone." };
        }
        /// <summary>Flips only the "Edge is uninstallable" rule. Null if the rule isn't there.</summary>
        public static string AllowEdge(string json)
        {
            var m = Regex.Match(json, "\"\\$comment\"\\s*:\\s*\"Edge is uninstallable[^\"]*\"(?:(?!\\$comment).)*?\"defaultState\"\\s*:\\s*\"(\\w+)\"", RegexOptions.Singleline | RegexOptions.IgnoreCase); if (!m.Success) return null; var g = m.Groups[1];
            return json.Substring(0, g.Index) + "enabled" + json.Substring(g.Index + g.Length);
        }
    }
}
