// Finds, downloads and installs new versions from the project's GitHub releases.
using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace StickTwin
{
    [DataContract]
    public class UpdateInfo
    {
        [DataMember] public string version;
        [DataMember] public string sha256;
        [DataMember] public long size;
        [DataMember] public string notes;
    }

    public class Updater
    {
        public const string Releases = "https://github.com/Goilath-Grouper/Sticktwin/releases";
        readonly string root;
        public Updater(string root = Releases) { this.root = root; }

        public static string Current
        {
            get { var v = Assembly.GetExecutingAssembly().GetName().Version; return v.Major + "." + v.Minor + "." + v.Build; }
        }

        static HttpWebResponse Get(string url)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var r = (HttpWebRequest)WebRequest.Create(url);
            r.UserAgent = "StickTwin/" + Current; r.Timeout = 20000; r.ReadWriteTimeout = 30000;
            r.CachePolicy = new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
            return (HttpWebResponse)r.GetResponse();
        }

        /// <summary>Returns the newer version, or null when this one is the newest.</summary>
        public UpdateInfo Check()
        {
            UpdateInfo u;
            try
            {
                using (var r = Get(root + "/latest/download/latest.json"))
                using (var s = r.GetResponseStream())
                    u = (UpdateInfo)new DataContractJsonSerializer(typeof(UpdateInfo)).ReadObject(s);
            }
            catch (WebException e)
            {
                var r = e.Response as HttpWebResponse;
                if (r != null && r.StatusCode == HttpStatusCode.NotFound) throw new CloneException("No updates have been posted yet.");
                throw new CloneException("Couldn't reach GitHub to check for updates.", e);
            }
            catch (SerializationException e) { throw new CloneException("The update information couldn't be read.", e); }
            if (u == null || !Regex.IsMatch(u.version ?? "", @"^\d{1,5}\.\d{1,5}\.\d{1,5}$") || !Regex.IsMatch(u.sha256 ?? "", "^[0-9a-fA-F]{64}$") || u.size <= 0 || u.size > 200000000)
                throw new CloneException("The update information couldn't be read.");
            Log.Info("Update check: newest is " + u.version + ", this is " + Current); return new Version(u.version) > new Version(Current) ? u : null;
        }

        /// <summary>Downloads the new app and only keeps it if it is exactly the file that was published.</summary>
        public void Download(UpdateInfo u, string to, IProgress<Progress> progress)
        {
            bool ok = false;
            try
            {
                var meter = new Meter("Downloading the update", progress);
                using (var r = Get(root + "/download/v" + u.version + "/StickTwin.exe"))
                using (var s = r.GetResponseStream())
                using (var f = File.Create(to))
                {
                    var b = new byte[65536]; int n; long got = 0;
                    while ((n = s.Read(b, 0, b.Length)) > 0)
                    {
                        got += n;
                        if (got > u.size) break;
                        f.Write(b, 0, n); meter.Report(got, u.size);
                    }
                }
                using (var f = File.OpenRead(to))
                using (var sha = new SHA256CryptoServiceProvider())
                    ok = f.Length == u.size && string.Equals(BitConverter.ToString(sha.ComputeHash(f)).Replace("-", ""), u.sha256, StringComparison.OrdinalIgnoreCase);
                if (!ok) throw new CloneException("The download was incomplete or damaged, so it wasn't installed. Try again.");
            }
            catch (WebException e) { throw new CloneException("The download failed. Check your internet connection and try again.", e); }
            finally { if (!ok) try { File.Delete(to); } catch (Exception) { } }
        }

        /// <summary>Windows won't overwrite a running program but does let it be renamed, so step aside and move the new one in.</summary>
        public static void Swap(string exe, string fresh)
        {
            string old = exe + ".old";
            File.Delete(old);
            File.Move(exe, old);
            try { File.Move(fresh, exe); }
            catch { File.Move(old, exe); throw; }
        }

        public static void CleanUp(string exe)
        {
            try { File.Delete(exe + ".new"); } catch (Exception) { }
            // The version just replaced can take a moment to let go of its file.
            System.Threading.Tasks.Task.Run(() =>
            {
                for (int i = 0; i < 10; i++)
                    try { File.Delete(exe + ".old"); return; } catch (Exception) { System.Threading.Thread.Sleep(500); }
            });
        }
    }
}
