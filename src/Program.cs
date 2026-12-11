using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace StepCapture
{
    internal static class Program
    {
        public const string Version = "0.1.0";

        [STAThread]
        private static int Main(string[] args)
        {
            // The manifest already declares per-monitor DPI awareness; this is a fallback.
            try { NativeMethods.SetProcessDpiAwarenessContext(new IntPtr(-4)); }
            catch (EntryPointNotFoundException) { NativeMethods.SetProcessDPIAware(); }

            if (args.Length > 0 && args[0] == "--selftest")
                return SelfTest.Run(args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "StepCaptureSelfTest"));

            bool created;
            using (var mutex = new Mutex(true, @"Local\StepCapture.SingleInstance", out created))
            {
                if (!created)
                {
                    MessageBox.Show("Step Capture is already running. Look for its icon in the notification area.", "Step Capture");
                    return 1;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += (s, e) => Log.Error("ui thread", e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Write("FATAL " + e.ExceptionObject);
                Application.Run(new TrayApp(Config.Load()));
                GC.KeepAlive(mutex);
            }
            return 0;
        }
    }

    /// <summary>
    /// Exercises the real capture and save path with synthetic events (no input is injected),
    /// then checks the zip. Writes a report to selftest.txt in the output folder. Exit code 0 = pass.
    /// </summary>
    internal static class SelfTest
    {
        public static int Run(string outDir)
        {
            Directory.CreateDirectory(outDir);
            string reportPath = Path.Combine(outDir, "selftest.txt");
            File.WriteAllText(reportPath, "");
            var report = new LineWriter(reportPath);
            int failures = 0;
            Action<bool, string> check = (ok, what) =>
            {
                report.AppendLine((ok ? "PASS " : "FAIL ") + what);
                if (!ok) { failures++; Log.Write("SELFTEST FAIL " + what); }
            };

            try
            {
                // Config parsing and exclusion rules
                Config cfg = Config.Parse(new[]
                {
                    "OutputFolder=" + outDir, "ImageFormat=jpg", "JpegQuality=80",
                    "ExcludeProcesses=KeePass.exe, Bitwarden", "ExcludeTitleContains=Passwordstate"
                });
                check(cfg.IsExcluded("keepass", ""), "process exclusion (case and .exe insensitive)");
                check(cfg.IsExcluded("chrome", "Passwordstate - Google Chrome"), "title exclusion");
                check(!cfg.IsExcluded("notepad", "Untitled - Notepad"), "normal window not excluded");

                // Hooks can be installed and removed
                NativeMethods.LowLevelProc proc = (n, w, l) => NativeMethods.CallNextHookEx(IntPtr.Zero, n, w, l);
                IntPtr h = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, proc, NativeMethods.GetModuleHandle(null), 0);
                check(h != IntPtr.Zero, "low-level mouse hook installs");
                if (h != IntPtr.Zero) check(NativeMethods.UnhookWindowsHookEx(h), "low-level mouse hook removes");
                GC.KeepAlive(proc);

                // Synthetic session through the real pipeline
                var primary = Screen.PrimaryScreen.Bounds;
                var center = new NativeMethods.POINT { X = primary.Left + primary.Width / 2, Y = primary.Top + primary.Height / 2 };
                IntPtr root = NativeMethods.RootWindowAt(center);
                IntPtr fg = NativeMethods.GetForegroundWindow();

                SessionWriter writer = SessionWriter.Create(cfg, "SelfTest");
                string workFolder = writer.Folder;
                var p = new Pipeline(cfg, writer);
                p.Enqueue(new CaptureRequest { Id = 1, Kind = "click", Button = 0, Pt = center, PointBased = true, DrawMarker = true, Target = root, Screenshot = true });
                p.Enqueue(new CaptureRequest { Kind = "amend-double", AmendTargetId = 1 });
                p.Enqueue(new CaptureRequest { Id = 2, Kind = "typing", Target = fg });
                p.Enqueue(new CaptureRequest { Kind = "amend-typing-shot", AmendTargetId = 2, Target = fg, Screenshot = true });
                p.Enqueue(new CaptureRequest { Id = 3, Kind = "shortcut", KeyText = "Ctrl+C", Target = fg, Screenshot = true });
                p.Enqueue(new CaptureRequest { Id = 4, Kind = "scroll", Wheel = "down", Pt = center, PointBased = true, Target = root });
                p.Enqueue(new CaptureRequest
                {
                    Id = 5, Kind = "drag", Button = 0, StartPt = new NativeMethods.POINT { X = center.X - 100, Y = center.Y - 50 },
                    Pt = center, PointBased = true, DrawMarker = true, Target = root, Screenshot = true
                });
                p.Enqueue(new CaptureRequest { Id = 6, Kind = "note", Note = "Self-test note <with> & markup", Pt = center, PointBased = true, Target = fg, Screenshot = true });
                string zip = p.CompleteAndFinalize(null);

                check(zip != null && File.Exists(zip), "zip created: " + zip);
                check(!Directory.Exists(workFolder), "working folder removed after verified zip");

                using (ZipArchive z = ZipFile.OpenRead(zip))
                {
                    var names = z.Entries.Select(e => e.FullName).ToList();
                    report.AppendLine("     entries: " + string.Join(", ", names));
                    check(names.Contains("steps.json") && names.Contains("steps.html"), "zip has steps.json and steps.html");
                    int images = names.Count(n => n.EndsWith(".jpg"));
                    check(images == 5, "5 screenshots (click, typing, shortcut, drag, note); found " + images);

                    string jsonText;
                    using (var r = new StreamReader(z.GetEntry("steps.json").Open())) jsonText = r.ReadToEnd();
                    var doc = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(jsonText);
                    var steps = ((System.Collections.ArrayList)doc["steps"]).Cast<Dictionary<string, object>>().ToList();
                    check(steps.Count == 6, "6 steps in steps.json; found " + steps.Count);
                    check((string)steps[0]["Action"] == "double-click", "double-click amendment applied");
                    check(steps[1]["Image"] != null, "typing step received its deferred screenshot");
                    check((string)steps[4]["Action"] == "drag" && steps[4]["StartMonitorX"] != null, "drag has start and end");
                    foreach (var s in steps) report.AppendLine("     " + s["Number"] + ". " + s["Description"]);

                    string html;
                    using (var r = new StreamReader(z.GetEntry("steps.html").Open())) html = r.ReadToEnd();
                    check(html.Contains("&lt;with&gt; &amp; markup"), "HTML escapes note text");
                    check(html.IndexOf((char)0x2014) < 0, "no em dashes in report");

                    var img = z.Entries.First(e => e.FullName.EndsWith(".jpg"));
                    using (var s = img.Open())
                    using (var ms = new MemoryStream())
                    {
                        s.CopyTo(ms);
                        ms.Position = 0;
                        using (var bmp = new System.Drawing.Bitmap(ms))
                        {
                            report.AppendLine("     first image " + bmp.Width + "x" + bmp.Height + ", primary monitor " + primary.Width + "x" + primary.Height);
                            check(bmp.Width == primary.Width && bmp.Height == primary.Height, "screenshot is one monitor at native resolution");
                        }
                    }
                }

                // Crash recovery: build a session, abandon it, recover it
                SessionWriter w2 = SessionWriter.Create(cfg, "SelfTest-Recover");
                var p2 = new Pipeline(cfg, w2);
                p2.Enqueue(new CaptureRequest { Id = 1, Kind = "click", Button = 1, Pt = center, PointBased = true, DrawMarker = true, Target = root, Screenshot = true });
                p2.Enqueue(new CaptureRequest { Id = 2, Kind = "key", KeyText = "Enter", Target = fg, Screenshot = true });
                p2.Enqueue(new CaptureRequest { Kind = "amend-double", AmendTargetId = 1 });
                // Drain without finalizing, as if the app died here.
                check(p2.DrainWithoutFinalize(30000), "recovery test pipeline drained");
                string recovered = SessionWriter.Recover(cfg, w2.Folder).Finalize(null);
                using (ZipArchive z = ZipFile.OpenRead(recovered))
                {
                    string jsonText;
                    using (var r = new StreamReader(z.GetEntry("steps.json").Open())) jsonText = r.ReadToEnd();
                    check(jsonText.Contains("\"double-click\"") && jsonText.Contains("Pressed Enter"), "recovered session replays steps and amendments");
                }
            }
            catch (Exception ex)
            {
                check(false, "unexpected exception: " + ex);
            }

            report.AppendLine(failures == 0 ? "RESULT: all checks passed" : "RESULT: " + failures + " check(s) failed");
            return failures == 0 ? 0 : 2;
        }

        /// <summary>Appends each report line to disk immediately, so a hang or crash still leaves a report.</summary>
        private sealed class LineWriter
        {
            private readonly string path;
            public LineWriter(string path) { this.path = path; }
            public void AppendLine(string line) { File.AppendAllText(path, line + Environment.NewLine); }
        }

    }
}
