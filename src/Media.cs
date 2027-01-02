// Trimming and joining videos with FFmpeg, and shrinking PDFs with Ghostscript.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace StickTwin
{
    public static class Cutter
    {
        static string Inv(double d) { return d.ToString("0.###", CultureInfo.InvariantCulture); }
        /// <summary>Reads 83, 1:23 or 1:02:03.5 as seconds. Null for nothing typed, -1 for something that isn't a time.</summary>
        public static double? Time(string s)
        {
            s = (s ?? "").Trim().Replace(',', '.'); if (s == "") return null; var m = Regex.Match(s, @"^(?:(?:(\d{1,3}):)?(\d{1,3}):)?(\d{1,5}(?:\.\d{1,3})?)$"); if (!m.Success) return -1; double sec = double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            if (m.Groups[2].Success && sec >= 60) return -1; return sec + (m.Groups[2].Success ? int.Parse(m.Groups[2].Value) * 60 : 0) + (m.Groups[1].Success ? int.Parse(m.Groups[1].Value) * 3600 : 0);
        }
        public static string Show(double s) { var t = TimeSpan.FromSeconds(Math.Round(s)); return t.TotalHours >= 1 ? (int)t.TotalHours + ":" + t.Minutes.ToString("00") + ":" + t.Seconds.ToString("00") : t.Minutes + ":" + t.Seconds.ToString("00"); }
        static Action<string> Watch(string phase, double seconds, IProgress<Progress> pr)
        {
            var keep = new StringBuilder(); var w = System.Diagnostics.Stopwatch.StartNew(); return s => { keep.Append(s); var m = Regex.Matches(keep.ToString(), @"out_time_(?:us|ms)=(\d+)"); if (m.Count == 0) return; double at = double.Parse(m[m.Count - 1].Groups[1].Value, CultureInfo.InvariantCulture) / 1e6 / seconds; keep.Length = 0; at = Math.Max(0, Math.Min(1, at)); var p = new Progress { Phase = phase, Done = (long)(at * 1000), Total = 1000, Plain = true }; if (at > 0.02) p.Left = TimeSpan.FromSeconds(w.Elapsed.TotalSeconds * (1 - at) / at); if (pr != null) pr.Report(p); };
        }
        const string Head = "-hide_banner -y -nostats -progress pipe:1 ", Good = "-c:v libx264 -crf 18 -preset medium -pix_fmt yuv420p -c:a aac -b:a 192k -movflags +faststart ";

        static string Make(string dir, string name, string ext, Func<string, bool> work)
        {
            string part = Path.Combine(dir, ".sticktwin-" + Guid.NewGuid().ToString("N") + ext); try { if (!work(part)) return null; string to = Squeeze.Free(dir, name, ext); File.Move(part, to); return to; } finally { try { if (File.Exists(part)) File.Delete(part); } catch (IOException) { } }
        }
        /// <summary>Keeps the part between two times. Without <paramref name="exact"/> nothing is re-encoded, so it's quick and loses no quality, but it can only start where the video has a whole picture.</summary>
        public static string Trim(string f, double? from, double? to, bool exact, IProgress<Progress> pr, CancellationToken c)
        {
            string ff = Tool.Ffmpeg(pr, c), o = ""; var i = Squeeze.Probe(ff, f, c); if (!i.Video && !i.Audio || i.Seconds <= 0) throw new CloneException("It couldn't be read as a video or song."); double a = from ?? 0, b = Math.Min(to ?? i.Seconds, i.Seconds);
            if (a >= i.Seconds) throw new CloneException("It's only " + Show(i.Seconds) + " long, so there's nothing after " + Show(a) + "."); if (b - a < 0.1) throw new CloneException("The end has to be after the start."); exact &= i.Video;
            string cut = Head + "-ss " + Inv(a) + " -i " + Exec.Q(f) + " -t " + Inv(b - a) + " ", name = Path.GetFileNameWithoutExtension(f) + " (trimmed)", dir = Path.GetDirectoryName(f);
            string made = Make(dir, name, exact ? ".mp4" : Path.GetExtension(f), p => Exec.Run(ff, cut + (exact ? "-map 0:v:0 -map 0:a:0? " + Good : "-map 0 -dn -ignore_unknown -c copy -avoid_negative_ts make_zero ") + Exec.Q(p), null, Watch("Trimming " + Path.GetFileName(f), b - a, pr), c, out o) == 0);
            if (made == null) throw new CloneException("It couldn't be trimmed. " + (o.Contains("No space") ? "The drive is full." : exact ? "The video may be damaged." : "Try again with “Cut exactly there” ticked.")); return made;
        }

        class Kind { public Squeeze.Info Info; public string Look; public double Rate; }
        static Kind Look(string ff, string f, CancellationToken c)
        {
            string o; Exec.Run(ff, "-hide_banner -i " + Exec.Q(f), null, null, c, out o); var k = new Kind { Info = Squeeze.Probe(ff, f, c) }; var v = Regex.Match(o, @"Stream #.*Video:(?!.*attached pic) (\w+).*?, (\w+)"); var t = Regex.Match(o, @"Stream #.*Video:.*?([\d.]+k?) tbn"); var r = Regex.Match(o, @"Stream #.*Video:.*?([\d.]+) fps"); var a = Regex.Match(o, @"Stream #.*Audio: (\w+).*?, (\d+) Hz, ([\w.]+)");
            k.Rate = r.Success ? double.Parse(r.Groups[1].Value, CultureInfo.InvariantCulture) : 30; k.Look = v.Groups[1].Value + v.Groups[2].Value + k.Info.Width + "x" + k.Info.Height + t.Groups[1].Value + "|" + a.Groups[1].Value + a.Groups[2].Value + a.Groups[3].Value + "|" + Path.GetExtension(f).ToLowerInvariant(); return k;
        }
        /// <summary>Puts videos one after the other. Ones from the same camera are joined as they are; others are first made alike.</summary>
        public static string Join(List<string> l, IProgress<Progress> pr, CancellationToken c, out bool asIs)
        {
            string ff = Tool.Ffmpeg(pr, c), o = "", dir = Path.GetDirectoryName(l[0]), name = Path.GetFileNameWithoutExtension(l[0]) + " (joined)"; asIs = false; var k = new List<Kind>(); foreach (var f in l) { var x = Look(ff, f, c); if (!x.Info.Video || x.Info.Seconds <= 0) throw new CloneException(Path.GetFileName(f) + " couldn't be read as a video."); k.Add(x); } double all = k.Sum(x => x.Info.Seconds);
            if (k.All(x => x.Look == k[0].Look))
            {
                string list = Path.GetTempFileName(); try
                {
                    File.WriteAllLines(list, l.Select(f => "file '" + f.Replace("\\", "/").Replace("'", "'\\''") + "'").ToArray(), new UTF8Encoding(false));
                    string made = Make(dir, name, Path.GetExtension(l[0]), p => Exec.Run(ff, Head + "-f concat -safe 0 -i " + Exec.Q(list) + " -map 0:v:0 -map 0:a:0? -c copy " + Exec.Q(p), null, Watch("Joining " + l.Count + " videos", all, pr), c, out o) == 0 && Math.Abs(Squeeze.Probe(ff, p, c).Seconds - all) < 1 + all * 0.02); if (made != null) { asIs = true; return made; }
                }
                finally { File.Delete(list); } Log.Info("Joining them as they are didn't work, so they're made alike first");
            }
            int w = k[0].Info.Width / 2 * 2, h = k[0].Info.Height / 2 * 2; double rate = Math.Min(60, Math.Max(10, k.Max(x => x.Rate))); var filter = new StringBuilder(); var ins = new StringBuilder();
            for (int i = 0; i < l.Count; i++)
            {
                ins.Append("-i " + Exec.Q(l[i]) + " "); filter.Append("[" + i + ":v:0]scale=" + w + ":" + h + ":force_original_aspect_ratio=decrease,pad=" + w + ":" + h + ":(ow-iw)/2:(oh-ih)/2,setsar=1,fps=" + Inv(rate) + ",format=yuv420p[v" + i + "];");
                filter.Append(k[i].Info.Audio ? "[" + i + ":a:0]aresample=48000,aformat=channel_layouts=stereo,apad,atrim=duration=" + Inv(k[i].Info.Seconds) + "[a" + i + "];" : "anullsrc=r=48000:cl=stereo,atrim=duration=" + Inv(k[i].Info.Seconds) + "[a" + i + "];");
            }
            for (int i = 0; i < l.Count; i++) filter.Append("[v" + i + "][a" + i + "]"); filter.Append("concat=n=" + l.Count + ":v=1:a=1[v][a]"); bool sound = k.Any(x => x.Info.Audio);
            string done = Make(dir, name, ".mp4", p => Exec.Run(ff, Head + ins + "-filter_complex \"" + filter + "\" -map \"[v]\" -map \"[a]\" " + Good + Exec.Q(p), null, Watch("Joining " + l.Count + " videos", all, pr), c, out o) == 0); if (done == null) throw new CloneException("They couldn't be joined. " + (o.Contains("No space") ? "The drive is full." : "One of the videos may be damaged.")); return done;
        }
    }

    public static class Pdf
    {
        static int Make(string tool, string f, string to, string how, IProgress<Progress> pr, CancellationToken c, out string o)
        {
            var keep = new StringBuilder(); int total = 0; string phase = "Making " + Path.GetFileName(f) + " smaller";
            Action<string> watch = s => { keep.Append(s); string t = keep.ToString(); var all = Regex.Match(t, @"Processing pages \d+ through (\d+)"); if (all.Success) total = int.Parse(all.Groups[1].Value); var m = Regex.Matches(t, @"Page (\d+)\r?\n"); if (m.Count > 0 && total > 0) pr.Report(new Progress { Phase = phase, Done = int.Parse(m[m.Count - 1].Groups[1].Value), Total = total, Plain = true }); if (keep.Length > 4000) keep.Remove(0, 3000); };
            return Exec.Run(tool, "-dSAFER -dBATCH -dNOPAUSE -sDEVICE=pdfwrite -dCompatibilityLevel=1.6 -dDetectDuplicateImages=true " + how + " -sOutputFile=" + Exec.Q(to.Replace("%", "%%")) + " " + Exec.Q(f), null, watch, c, out o);
        }
        public static string Shrink(SqueezeJob j, string f, string to, IProgress<Progress> pr, CancellationToken c)
        {
            string tool = Tool.Ghost(pr, c), o; Func<string, int, string> at = (set, dpi) => "-dPDFSETTINGS=/" + set + (dpi == 0 ? "" : " -dColorImageDownsampleType=/Bicubic -dGrayImageDownsampleType=/Bicubic -dColorImageResolution=" + dpi + " -dGrayImageResolution=" + dpi + " -dMonoImageResolution=" + Math.Max(150, dpi * 2) + " -dColorImageDownsampleThreshold=1.0 -dGrayImageDownsampleThreshold=1.0");
            var tries = j.Quality == Quality.High ? new[] { at("printer", 0) } : j.Quality == Quality.Small ? new[] { at("screen", 0) } : j.Quality == Quality.Fit ? new[] { at("printer", 0), at("ebook", 0), at("ebook", 110), at("screen", 72), at("screen", 50), at("screen", 36) } : new[] { at("ebook", 0) };
            foreach (var t in tries)
            {
                int code = Make(tool, f, to, t, pr, c, out o); if (code != 0 || !File.Exists(to) || new FileInfo(to).Length < 200) throw new CloneException(Regex.IsMatch(o, "password|encrypt", RegexOptions.IgnoreCase) ? "It's locked with a password, so it can't be made smaller." : "This PDF couldn't be read. It may be damaged.");
                if (j.Quality != Quality.Fit || new FileInfo(to).Length <= j.TargetMB * 1000000L) return ".pdf";
            }
            throw new CloneException("It can't be made to fit in " + j.TargetMB + " MB. Try splitting it, or a bigger size.");
        }
    }
}
