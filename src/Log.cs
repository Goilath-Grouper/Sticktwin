// "Log for Claude": a plain text record of what the app did, kept on this PC and only sent if the person sends it.
// Passwords and drive serial numbers are never passed in, and the Windows user name is taken out of paths.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Win32;

namespace StickTwin
{
    public static class Log
    {
        const int KeepFiles = 20; const long MaxFile = 5 << 20; const string End = "=== closed normally ===";
        static readonly object gate = new object(); static StreamWriter w; static string folder, current, head = ""; static long size; static int part;
        static readonly string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), user = Environment.UserName;
        public static bool On { get { return w != null; } }
        public static string Folder { get { return folder; } }

        public static string FolderFor(string exe)
        {
            return Install.IsInstalled(exe) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "StickTwin", "logs") : Path.Combine(Path.GetDirectoryName(exe), "StickTwin-logs");
        }
        public static void SetFolder(string f) { folder = f; }
        static List<string> Files() { try { return Directory.GetFiles(folder, "StickTwin log *.txt").OrderBy(f => f, StringComparer.Ordinal).ToList(); } catch (Exception) { return new List<string>(); } }

        /// <summary>Returns false when nothing can be written there.</summary>
        public static bool Start(string about)
        {
            lock (gate)
            {
                if (w != null) return true;
                head = about; part = 0; bool crashed = false; string last = null;
                try { last = Files().LastOrDefault(); if (last != null) crashed = !Tail(last, 400).Contains(End) && !Busy(last); } catch (Exception) { }
                if (!Open()) return false;
                if (crashed) Put("NOTE", "The session before this one didn't close normally (crash, power loss or forced close): " + Path.GetFileName(last));
                return true;
            }
        }
        static bool Open()
        {
            try
            {
                Directory.CreateDirectory(folder);
                current = Path.Combine(folder, "StickTwin log " + DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss.fff") + (part > 0 ? " part " + (part + 1) : "") + ".txt");
                w = new StreamWriter(new FileStream(current, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(true)) { AutoFlush = true }; size = 0;
                foreach (var l in head.Split('\n')) Put("INFO", l);
                var f = Files(); for (int i = 0; i < f.Count - KeepFiles; i++) try { File.Delete(f[i]); } catch (Exception) { }
                return true;
            }
            catch (Exception) { w = null; return false; }
        }
        public static void Stop() { lock (gate) { if (w == null) return; Put("INFO", End); try { w.Dispose(); } catch (Exception) { } w = null; } }

        public static string Clean(string s)
        {
            if (home.Length > 3) s = Swap(s, home, "%USERPROFILE%");
            if (user.Length > 2) s = Swap(s, "\\" + user + "\\", "\\(user)\\");
            return s;
        }
        static string Swap(string s, string what, string with)
        {
            int i; while ((i = s.IndexOf(what, StringComparison.OrdinalIgnoreCase)) >= 0) s = s.Substring(0, i) + with + s.Substring(i + what.Length);
            return s;
        }
        static void Put(string kind, string s)
        {
            try
            {
                string l = DateTime.Now.ToString("HH:mm:ss.fff") + "  " + kind.PadRight(5) + "  " + Clean(s).Replace("\r", "").TrimEnd(new[] { '\n' }).Replace("\n", "\r\n                       ");
                w.WriteLine(l); size += l.Length + 2;
            }
            catch (Exception) { }          // logging must never break the job it's watching
        }
        static void Write(string kind, string s)
        {
            if (w == null) return;
            lock (gate)
            {
                if (w == null) return;
                Put(kind, s ?? "");
                if (size > MaxFile) { Put("INFO", "Continues in the next file. " + End); try { w.Dispose(); } catch (Exception) { } w = null; part++; Open(); }
            }
        }
        public static void Info(string s) { Write("INFO", s); }
        public static void Click(string s) { Write("USER", s); }
        public static void Warn(string s) { Write("WARN", s); }
        public static void Error(string where, Exception e) { if (w != null) Write("ERROR", where + "\n" + e); }

        public static string Cut(string s, int max) { s = (s ?? "").Trim(); return s.Length <= max ? s : s.Substring(0, max / 2) + "\n… (" + (s.Length - max) + " characters left out) …\n" + s.Substring(s.Length - max / 2); }
        /// <summary>Still being written by another StickTwin window, so it isn't a crash.</summary>
        static bool Busy(string f) { try { using (new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read)) return false; } catch (IOException) { return true; } }
        static string Tail(string f, int n)
        {
            using (var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { s.Position = Math.Max(0, s.Length - n); return new StreamReader(s, Encoding.UTF8).ReadToEnd(); }
        }

        /// <summary>One text to send: the newest sessions, oldest first, within a size that is easy to attach.</summary>
        public static string Bundle(string extra, int maxChars, int sessions = 5)
        {
            var parts = new List<string>(); int left = maxChars;
            foreach (var f in Files().AsEnumerable().Reverse().Take(sessions))
            {
                if (left < 2000) break;
                string t; try { t = Tail(f, 8 << 20); } catch (Exception) { continue; }
                if (t.Length > left) t = t.Substring(0, Math.Min(1500, left / 4)) + "\r\n… middle of this session left out …\r\n" + t.Substring(t.Length - left * 3 / 4);
                left -= t.Length; parts.Insert(0, "######## " + Path.GetFileName(f) + "\r\n" + t);
            }
            return "StickTwin log for Claude, made " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + "\r\nPlease find out what went wrong and fix it. The newest session is at the end.\r\n\r\n" + Clean(extra).Replace("\r", "").Replace("\n", "\r\n") + "\r\n\r\n" + string.Join("\r\n\r\n", parts.ToArray());
        }
        public static void DeleteAll() { bool on = On; string h = head; Stop(); foreach (var f in Files()) try { File.Delete(f); } catch (Exception) { } if (on) Start(h); }

        public static string About(string exe, string[] args)
        {
            var b = new StringBuilder();
            b.Append("StickTwin " + Updater.Current + (Install.IsInstalled(exe) ? " installed" : " portable") + (args.Length > 0 ? ", started with " + string.Join(" ", args) : "") + "\n");
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                    if (k != null) b.Append("Windows: " + k.GetValue("ProductName") + " " + k.GetValue("DisplayVersion") + ", build " + k.GetValue("CurrentBuild") + "." + k.GetValue("UBR") + (Environment.Is64BitProcess ? ", 64-bit" : ", 32-bit") + "\n");
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full")) if (k != null) b.Append(".NET Framework: " + k.GetValue("Version") + " (release " + k.GetValue("Release") + ")\n");
                b.Append("Language: " + System.Globalization.CultureInfo.CurrentCulture.Name + ", processors: " + Environment.ProcessorCount + ", administrator: " + new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator) + "\n");
            }
            catch (Exception e) { b.Append("(some details couldn't be read: " + e.Message + ")\n"); }
            return b.Append("Running from: " + exe).ToString();
        }

        /// <summary>What Windows itself recorded about disks and USB around the time something failed.</summary>
        public static void WindowsEvents(DateTime since)
        {
            if (w == null) return;
            try
            {
                var want = new[] { "disk", "partmgr", "volmgr", "volsnap", "ntfs", "exfat", "fastfat", "usbstor", "uaspstor", "usbhub", "kernel-pnp", "virtual disk service" }; var found = new List<string>();
                using (var log = new EventLog("System"))
                    for (int i = log.Entries.Count - 1, seen = 0; i >= 0 && seen < 1500 && found.Count < 25; i--, seen++)
                    {
                        var e = log.Entries[i]; if (e.TimeGenerated < since.AddSeconds(-5)) break;
                        if (want.Any(x => e.Source.IndexOf(x, StringComparison.OrdinalIgnoreCase) >= 0)) found.Insert(0, e.TimeGenerated.ToString("HH:mm:ss") + " " + e.EntryType + " " + e.Source + " " + (e.InstanceId & 0xFFFF) + ": " + Cut(e.Message.Replace("\r", " ").Replace("\n", " "), 300));
                    }
                Info(found.Count == 0 ? "Windows recorded no disk or USB events during this." : "Windows' own disk and USB events:\n" + string.Join("\n", found.ToArray()));
            }
            catch (Exception e) { Info("Windows' event log couldn't be read: " + e.Message); }
        }
    }

    /// <summary>Passes progress on to the window and notes it down every tenth of the way, or every 30 seconds.</summary>
    public class LoggedProgress : IProgress<Progress>
    {
        readonly IProgress<Progress> next; readonly object gate = new object(); string phase; int tenth; readonly Stopwatch since = Stopwatch.StartNew();
        public LoggedProgress(IProgress<Progress> next) { this.next = next; }
        public void Report(Progress p)
        {
            next.Report(p); if (!Log.On) return;
            lock (gate)
            {
                int t = p.Total > 0 ? (int)(p.Done * 10.0 / p.Total) : 0;
                if (p.Phase == phase && t <= tenth && since.Elapsed.TotalSeconds < 30) return;
                phase = p.Phase; tenth = t; since.Restart();
                Log.Info(p.Phase + (p.Total > 0 ? " " + (int)(p.Done * 100.0 / p.Total) + "%, " + p.Done + " of " + p.Total + (p.BytesPerSecond > 0 ? ", " + Text.Size((long)p.BytesPerSecond) + "/s" : "") : ""));
            }
        }
    }
}
