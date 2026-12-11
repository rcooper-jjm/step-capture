using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace StepCapture
{
    public sealed class SessionInfo
    {
        public string Name { get; set; }
        public string Start { get; set; }
        public string End { get; set; }
        public string Computer { get; set; }
        public string OS { get; set; }
        public string App { get; set; }
        public string Format { get; set; }
        public List<string> Monitors { get; set; }
        public int StepCount { get; set; }
    }

    public sealed class Step
    {
        public int Number { get; set; }
        public int Id { get; set; }
        public string Time { get; set; }
        public string Action { get; set; }
        public string Description { get; set; }
        public string Button { get; set; }
        public string Key { get; set; }
        public string Wheel { get; set; }
        public string Note { get; set; }
        public string WindowTitle { get; set; }
        public string WindowClass { get; set; }
        public string Process { get; set; }
        public bool Excluded { get; set; }
        public string ElementName { get; set; }
        public string ElementType { get; set; }
        public string ElementAutomationId { get; set; }
        public string ElementClass { get; set; }
        public bool ElementIsPassword { get; set; }
        public int? ScreenX { get; set; }
        public int? ScreenY { get; set; }
        public int? MonitorIndex { get; set; }
        public int? MonitorLeft { get; set; }
        public int? MonitorTop { get; set; }
        public int? MonitorWidth { get; set; }
        public int? MonitorHeight { get; set; }
        public int? MonitorX { get; set; }
        public int? MonitorY { get; set; }
        public int? StartMonitorX { get; set; }
        public int? StartMonitorY { get; set; }
        public string Image { get; set; }
        public string ScreenshotNote { get; set; }
    }

    public sealed class Amend
    {
        public string Kind { get; set; }
        public int TargetId { get; set; }
        public string Image { get; set; }
        public string ScreenshotNote { get; set; }
        public int? MonitorIndex { get; set; }
        public int? MonitorLeft { get; set; }
        public int? MonitorTop { get; set; }
        public int? MonitorWidth { get; set; }
        public int? MonitorHeight { get; set; }
    }

    /// <summary>
    /// Owns one recording's working folder under %LOCALAPPDATA%\StepCapture\sessions.
    /// Every step is appended to steps.jsonl as it happens, so a crash loses nothing that
    /// "Recover unsaved recordings" cannot rebuild.
    /// </summary>
    internal sealed class SessionWriter
    {
        private static readonly string[] TrayClasses =
        {
            "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "NotifyIconOverflowWindow", "TopLevelWindowForOverflowXamlIsland"
        };

        private readonly Config cfg;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        private readonly List<Step> steps = new List<Step>();
        private readonly Dictionary<int, Step> byId = new Dictionary<int, Step>();
        private readonly SessionInfo info;

        public string Folder { get; private set; }

        public static string SessionsRoot
        {
            get { return Path.Combine(Log.DataDir, "sessions"); }
        }

        private SessionWriter(Config cfg, string folder, SessionInfo info)
        {
            this.cfg = cfg;
            Folder = folder;
            this.info = info;
        }

        public static SessionWriter Create(Config cfg, string name)
        {
            string folder = Path.Combine(SessionsRoot, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + name);
            Directory.CreateDirectory(folder);
            var info = new SessionInfo
            {
                Name = name,
                Start = Iso(DateTime.Now),
                Computer = Environment.MachineName,
                OS = Environment.OSVersion.VersionString,
                App = "Step Capture " + Program.Version,
                Format = "step-capture/1",
                Monitors = Screen.AllScreens.Select((s, i) => string.Format("{0}: {1}x{2} at ({3},{4}){5}",
                    i + 1, s.Bounds.Width, s.Bounds.Height, s.Bounds.Left, s.Bounds.Top, s.Primary ? " primary" : "")).ToList()
            };
            var w = new SessionWriter(cfg, folder, info);
            File.WriteAllText(Path.Combine(folder, "session.json"), w.json.Serialize(info));
            return w;
        }

        /// <summary>Rebuilds a session from its working folder after a crash or forced exit.</summary>
        public static SessionWriter Recover(Config cfg, string folder)
        {
            var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            string sessionPath = Path.Combine(folder, "session.json");
            SessionInfo info = File.Exists(sessionPath)
                ? js.Deserialize<SessionInfo>(File.ReadAllText(sessionPath))
                : new SessionInfo { Name = Path.GetFileName(folder), Start = "", Format = "step-capture/1" };
            var w = new SessionWriter(cfg, folder, info);
            string log = Path.Combine(folder, "steps.jsonl");
            if (File.Exists(log))
            {
                foreach (string line in File.ReadAllLines(log))
                {
                    if (line.Length < 3) continue;
                    try
                    {
                        if (line.StartsWith("S\t")) w.AddStep(js.Deserialize<Step>(line.Substring(2)));
                        else if (line.StartsWith("A\t")) w.ApplyAmend(js.Deserialize<Amend>(line.Substring(2)));
                    }
                    catch (Exception ex)
                    {
                        Log.Error("recover line", ex); // a torn last line after a crash is expected
                    }
                }
            }
            return w;
        }

        public void Apply(CaptureResult res)
        {
            CaptureRequest r = res.Request;
            string imageName = null;

            if (r.Kind.StartsWith("amend-"))
            {
                if (res.Image != null) imageName = SaveImage(res.Image, r.AmendTargetId);
                var a = new Amend
                {
                    Kind = r.Kind,
                    TargetId = r.AmendTargetId,
                    Image = imageName,
                    ScreenshotNote = res.ScreenshotNote,
                    MonitorIndex = res.MonitorIndex,
                    MonitorLeft = res.MonitorBounds.Left,
                    MonitorTop = res.MonitorBounds.Top,
                    MonitorWidth = res.MonitorBounds.Width,
                    MonitorHeight = res.MonitorBounds.Height
                };
                ApplyAmend(a);
                AppendLine("A", json.Serialize(a));
                return;
            }

            if (res.Image != null) imageName = SaveImage(res.Image, r.Id);
            Rectangle b = res.MonitorBounds;
            var s = new Step
            {
                Id = r.Id,
                Time = Iso(r.Time),
                Action = r.Kind,
                Button = r.Button >= 0 ? new[] { "left", "right", "middle" }[Math.Min(r.Button, 2)] : null,
                Key = r.KeyText,
                Wheel = r.Wheel,
                Note = r.Note,
                Excluded = res.Excluded,
                WindowTitle = res.Excluded ? "[excluded window]" : res.WindowTitle,
                WindowClass = res.WindowClass,
                Process = res.Process,
                MonitorIndex = res.MonitorIndex,
                MonitorLeft = b.Left,
                MonitorTop = b.Top,
                MonitorWidth = b.Width,
                MonitorHeight = b.Height,
                Image = imageName,
                ScreenshotNote = res.ScreenshotNote
            };
            if (r.PointBased)
            {
                s.ScreenX = r.Pt.X;
                s.ScreenY = r.Pt.Y;
                s.MonitorX = r.Pt.X - b.Left;
                s.MonitorY = r.Pt.Y - b.Top;
                if (r.Kind == "drag")
                {
                    s.StartMonitorX = r.StartPt.X - b.Left;
                    s.StartMonitorY = r.StartPt.Y - b.Top;
                }
            }
            if (res.Element != null)
            {
                s.ElementName = res.Element.Name;
                s.ElementType = res.Element.Type;
                s.ElementAutomationId = res.Element.AutomationId;
                s.ElementClass = res.Element.ClassName;
                s.ElementIsPassword = res.Element.IsPassword;
            }
            AddStep(s);
            AppendLine("S", json.Serialize(s));
        }

        private void AddStep(Step s)
        {
            steps.Add(s);
            byId[s.Id] = s;
        }

        private void ApplyAmend(Amend a)
        {
            Step s;
            if (!byId.TryGetValue(a.TargetId, out s)) return;
            if (a.Kind == "amend-double")
            {
                s.Action = "double-click";
            }
            else if (a.Kind == "amend-typing-shot")
            {
                s.Image = a.Image;
                s.ScreenshotNote = a.ScreenshotNote;
                if (a.MonitorIndex.HasValue)
                {
                    s.MonitorIndex = a.MonitorIndex;
                    s.MonitorLeft = a.MonitorLeft;
                    s.MonitorTop = a.MonitorTop;
                    s.MonitorWidth = a.MonitorWidth;
                    s.MonitorHeight = a.MonitorHeight;
                }
            }
        }

        private string SaveImage(Bitmap bmp, int id)
        {
            string name = string.Format("step-{0:D4}.{1}", id, cfg.ImageExtension);
            string path = Path.Combine(Folder, name);
            if (cfg.ImageExtension == "png")
            {
                bmp.Save(path, ImageFormat.Png);
            }
            else
            {
                ImageCodecInfo jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
                using (var ps = new EncoderParameters(1))
                {
                    ps.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)cfg.JpegQuality);
                    bmp.Save(path, jpeg, ps);
                }
            }
            return name;
        }

        private void AppendLine(string tag, string body)
        {
            File.AppendAllText(Path.Combine(Folder, "steps.jsonl"), tag + "\t" + body + "\n", new UTF8Encoding(false));
        }

        /// <summary>
        /// Writes steps.json and steps.html, zips the folder into the output folder, verifies the zip,
        /// then removes the working folder. Returns null (and removes the folder) if there are no steps.
        /// </summary>
        public string Finalize(DateTime? trimTrayAfter)
        {
            if (trimTrayAfter.HasValue) TrimTrayClicks(trimTrayAfter.Value);

            if (steps.Count == 0)
            {
                TryDeleteFolder();
                return null;
            }

            for (int i = 0; i < steps.Count; i++)
            {
                steps[i].Number = i + 1;
                steps[i].Description = Describe(steps[i]);
            }
            info.StepCount = steps.Count;
            info.End = string.IsNullOrEmpty(info.End) ? steps[steps.Count - 1].Time : info.End;

            var doc = new Dictionary<string, object> { { "session", info }, { "steps", steps } };
            File.WriteAllText(Path.Combine(Folder, "steps.json"), PrettyJson(json.Serialize(doc)), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(Folder, "steps.html"), HtmlReport.Build(info, steps), new UTF8Encoding(false));

            string outDir = cfg.ResolvedOutputFolder;
            Directory.CreateDirectory(outDir);
            string zipPath = UniquePath(outDir, SafeName(info.Name), ".zip");
            string tmpZip = zipPath + ".partial";
            if (File.Exists(tmpZip)) File.Delete(tmpZip);

            var files = Directory.GetFiles(Folder).Where(f =>
            {
                string n = Path.GetFileName(f);
                return n != "steps.jsonl" && n != "session.json";
            }).ToList();

            using (ZipArchive zip = ZipFile.Open(tmpZip, ZipArchiveMode.Create))
            {
                foreach (string f in files)
                {
                    bool isImage = f.EndsWith(".jpg") || f.EndsWith(".png");
                    zip.CreateEntryFromFile(f, Path.GetFileName(f), isImage ? CompressionLevel.NoCompression : CompressionLevel.Optimal);
                }
            }

            using (ZipArchive check = ZipFile.OpenRead(tmpZip))
            {
                if (check.Entries.Count != files.Count)
                    throw new IOException("Zip verification failed: expected " + files.Count + " entries, found " + check.Entries.Count +
                        ". The recording is still in " + Folder);
            }
            File.Move(tmpZip, zipPath);
            TryDeleteFolder();
            return zipPath;
        }

        private void TrimTrayClicks(DateTime after)
        {
            // Stopping from the tray icon records clicks on the taskbar. Drop those trailing steps.
            while (steps.Count > 0)
            {
                Step last = steps[steps.Count - 1];
                DateTime t;
                bool recent = DateTime.TryParse(last.Time, CultureInfo.InvariantCulture, DateTimeStyles.None, out t) && t >= after;
                if (!recent || !TrayClasses.Contains(last.WindowClass)) break;
                if (!string.IsNullOrEmpty(last.Image))
                {
                    try { File.Delete(Path.Combine(Folder, last.Image)); } catch { }
                }
                steps.RemoveAt(steps.Count - 1);
                byId.Remove(last.Id);
            }
        }

        private void TryDeleteFolder()
        {
            try { Directory.Delete(Folder, true); }
            catch (Exception ex) { Log.Error("delete session folder", ex); }
        }

        public static string Describe(Step s)
        {
            string where = string.IsNullOrEmpty(s.WindowTitle) ? "" : " in '" + s.WindowTitle + "'";
            string target = ElementText(s);
            string text;
            switch (s.Action)
            {
                case "click":
                case "double-click":
                    text = Cap(s.Button ?? "left") + (s.Action == "double-click" ? " double-click" : " click") +
                           (target.Length > 0 ? " on " + target : "") + where;
                    break;
                case "drag":
                    text = Cap(s.Button ?? "left") + " drag from (" + s.StartMonitorX + "," + s.StartMonitorY + ") to (" +
                           s.MonitorX + "," + s.MonitorY + ")" + (target.Length > 0 ? " onto " + target : "") + where;
                    break;
                case "scroll":
                    text = "Mouse wheel scroll " + (s.Wheel ?? "") + where;
                    break;
                case "typing":
                    text = "Keyboard input" + (s.ElementIsPassword ? " in a password field" : (target.Length > 0 ? " in " + target : "")) + where;
                    break;
                case "shortcut":
                case "key":
                    text = "Pressed " + s.Key + (target.Length > 0 && !s.ElementIsPassword ? " in " + target : "") + where;
                    break;
                case "note":
                    text = "Note: " + s.Note;
                    break;
                default:
                    text = s.Action + where;
                    break;
            }
            if (!string.IsNullOrEmpty(s.ScreenshotNote)) text += " (screenshot " + s.ScreenshotNote.Replace("suppressed: ", "suppressed, ") + ")";
            return text;
        }

        private static string ElementText(Step s)
        {
            if (s.Excluded) return "";
            string name = !string.IsNullOrEmpty(s.ElementName) ? s.ElementName : s.ElementAutomationId;
            string type = s.ElementType ?? "";
            if (!string.IsNullOrEmpty(name)) return "'" + name + "'" + (type.Length > 0 ? " (" + type + ")" : "");
            return type.Length > 0 ? "a " + type : "";
        }

        private static string Cap(string s)
        {
            return s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s.Substring(1);
        }

        public static string Iso(DateTime t)
        {
            return t.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture);
        }

        public static string SafeName(string name)
        {
            var sb = new StringBuilder();
            foreach (char c in name.Trim())
                sb.Append(Path.GetInvalidFileNameChars().Contains(c) ? '_' : c);
            string s = sb.ToString().Trim('.', ' ');
            return s.Length == 0 ? "Recording" : (s.Length > 80 ? s.Substring(0, 80) : s);
        }

        private static string UniquePath(string dir, string baseName, string ext)
        {
            string p = Path.Combine(dir, baseName + ext);
            for (int i = 2; File.Exists(p) || File.Exists(p + ".partial"); i++)
                p = Path.Combine(dir, baseName + "-" + i + ext);
            return p;
        }

        // Minimal indenter so steps.json is readable in an editor. Safe because it tracks string literals.
        private static string PrettyJson(string compact)
        {
            var sb = new StringBuilder(compact.Length * 2);
            int indent = 0;
            bool inString = false;
            for (int i = 0; i < compact.Length; i++)
            {
                char c = compact[i];
                if (inString)
                {
                    sb.Append(c);
                    if (c == '\\' && i + 1 < compact.Length) { sb.Append(compact[++i]); }
                    else if (c == '"') inString = false;
                    continue;
                }
                switch (c)
                {
                    case '"': inString = true; sb.Append(c); break;
                    case '{':
                    case '[':
                        sb.Append(c).Append('\n').Append(' ', ++indent * 2); break;
                    case '}':
                    case ']':
                        sb.Append('\n').Append(' ', --indent * 2).Append(c); break;
                    case ',':
                        sb.Append(c).Append('\n').Append(' ', indent * 2); break;
                    case ':':
                        sb.Append(": "); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }
    }

    internal static class HtmlReport
    {
        public static string Build(SessionInfo info, List<Step> steps)
        {
            var sb = new StringBuilder();
            sb.Append("<!doctype html>\n<html lang=\"en\"><head><meta charset=\"utf-8\">");
            sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
            sb.Append("<title>").Append(H(info.Name)).Append(" steps</title><style>");
            sb.Append(":root{--bg:#f7f7f5;--fg:#1d1d1b;--muted:#6b6b66;--card:#fff;--line:#deded8;--accent:#b3261e}");
            sb.Append("@media (prefers-color-scheme:dark){:root{--bg:#161615;--fg:#ececea;--muted:#a3a39d;--card:#20201e;--line:#34342f;--accent:#ff8a80}}");
            sb.Append("body{margin:0;background:var(--bg);color:var(--fg);font:15px/1.5 'Segoe UI',system-ui,sans-serif}");
            sb.Append("main{max-width:1200px;margin:0 auto;padding:24px 16px 64px}h1{margin:0 0 4px;font-size:24px}");
            sb.Append(".meta{color:var(--muted);margin:0 0 24px}ol.toc{columns:2 320px;padding-left:24px;margin:0 0 32px}");
            sb.Append("ol.toc a{color:inherit}section{background:var(--card);border:1px solid var(--line);border-radius:8px;padding:16px;margin:0 0 20px}");
            sb.Append("h2{font-size:17px;margin:0 0 6px}h2 .time{color:var(--muted);font-weight:400;font-size:14px;margin-left:8px}");
            sb.Append(".desc{margin:0 0 10px}.note{border-left:3px solid var(--accent);padding-left:10px}");
            sb.Append("dl{display:grid;grid-template-columns:max-content 1fr;gap:2px 12px;margin:0 0 12px;font-size:13px;color:var(--muted)}");
            sb.Append("dd{margin:0;word-break:break-word}img{max-width:100%;height:auto;border:1px solid var(--line);border-radius:4px}");
            sb.Append(".flag{color:var(--accent)}</style></head><body><main>\n");

            sb.Append("<h1>").Append(H(info.Name)).Append("</h1>\n<p class=\"meta\">")
              .Append(steps.Count).Append(" steps, recorded ").Append(H(Short(info.Start))).Append(" to ").Append(H(Short(info.End)))
              .Append(" on ").Append(H(info.Computer)).Append(" (").Append(H(info.App)).Append(")</p>\n<ol class=\"toc\">");
            foreach (Step s in steps)
                sb.Append("<li><a href=\"#step-").Append(s.Number).Append("\">").Append(H(s.Description)).Append("</a></li>");
            sb.Append("</ol>\n");

            foreach (Step s in steps)
            {
                sb.Append("<section id=\"step-").Append(s.Number).Append("\"><h2>Step ").Append(s.Number)
                  .Append("<span class=\"time\">").Append(H(TimeOnly(s.Time))).Append("</span></h2>");
                sb.Append("<p class=\"desc").Append(s.Action == "note" ? " note" : "").Append("\">").Append(H(s.Description)).Append("</p><dl>");
                Row(sb, "Window", s.WindowTitle);
                Row(sb, "Process", s.Process);
                if (!string.IsNullOrEmpty(s.ElementType) || !string.IsNullOrEmpty(s.ElementName))
                    Row(sb, "Element", (s.ElementName ?? "") + (string.IsNullOrEmpty(s.ElementType) ? "" : " [" + s.ElementType + "]") +
                        (string.IsNullOrEmpty(s.ElementAutomationId) ? "" : " id=" + s.ElementAutomationId));
                if (s.MonitorX.HasValue)
                    Row(sb, "Cursor", "(" + s.MonitorX + ", " + s.MonitorY + ") on monitor " + s.MonitorIndex);
                sb.Append("</dl>");
                if (!string.IsNullOrEmpty(s.Image))
                    sb.Append("<a href=\"").Append(H(s.Image)).Append("\"><img loading=\"lazy\" src=\"").Append(H(s.Image))
                      .Append("\" alt=\"Screenshot for step ").Append(s.Number).Append("\"></a>");
                else if (!string.IsNullOrEmpty(s.ScreenshotNote))
                    sb.Append("<p class=\"flag\">Screenshot ").Append(H(s.ScreenshotNote)).Append("</p>");
                sb.Append("</section>\n");
            }
            sb.Append("</main></body></html>\n");
            return sb.ToString();
        }

        private static void Row(StringBuilder sb, string label, string value)
        {
            if (string.IsNullOrEmpty(value)) return;
            sb.Append("<dt>").Append(label).Append("</dt><dd>").Append(H(value)).Append("</dd>");
        }

        private static string H(string s)
        {
            return WebUtility.HtmlEncode(s ?? "");
        }

        private static string Short(string iso)
        {
            return string.IsNullOrEmpty(iso) || iso.Length < 19 ? (iso ?? "") : iso.Substring(0, 19).Replace('T', ' ');
        }

        private static string TimeOnly(string iso)
        {
            return string.IsNullOrEmpty(iso) || iso.Length < 19 ? (iso ?? "") : iso.Substring(11, 8);
        }
    }
}
