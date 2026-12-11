using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Forms;

namespace StepCapture
{
    /// <summary>Raw event from the hooks. Built on the UI thread, so it holds only cheap data.</summary>
    internal sealed class CaptureRequest
    {
        public int Id;                 // 0 for amendments
        public string Kind;            // click, drag, scroll, typing, shortcut, key, note, amend-double, amend-typing-shot
        public DateTime Time = DateTime.Now;
        public NativeMethods.POINT Pt;
        public NativeMethods.POINT StartPt;
        public bool PointBased;        // screenshot the monitor under Pt rather than under Target
        public bool DrawMarker;
        public int Button = -1;        // 0 left, 1 right, 2 middle
        public IntPtr Target;
        public string KeyText;
        public string Wheel;
        public string Note;
        public bool Screenshot;
        public int AmendTargetId;
    }

    internal sealed class ElementInfo
    {
        public string Name;
        public string Type;
        public string AutomationId;
        public string ClassName;
        public bool IsPassword;
    }

    internal sealed class CaptureResult
    {
        public CaptureRequest Request;
        public string WindowTitle = "";
        public string WindowClass = "";
        public string Process = "";
        public bool Excluded;
        public ElementInfo Element;
        public Bitmap Image;
        public string ScreenshotNote;
        public int MonitorIndex = -1;
        public Rectangle MonitorBounds;
    }

    /// <summary>
    /// Two worker threads: capture (window info, screenshot, UI Automation) and writer (encode, save, log).
    /// Hook callbacks only enqueue, so input is never delayed by capture work.
    /// </summary>
    internal sealed class Pipeline
    {
        private readonly Config cfg;
        private readonly SessionWriter writer;
        private readonly BlockingCollection<CaptureRequest> requests = new BlockingCollection<CaptureRequest>();
        private readonly BlockingCollection<CaptureResult> results = new BlockingCollection<CaptureResult>(12);
        private readonly Dictionary<uint, string> processNames = new Dictionary<uint, string>();
        private readonly Thread captureThread;
        private readonly Thread writerThread;

        public Pipeline(Config cfg, SessionWriter writer)
        {
            this.cfg = cfg;
            this.writer = writer;
            captureThread = new Thread(CaptureLoop) { IsBackground = true, Name = "capture" };
            writerThread = new Thread(WriterLoop) { IsBackground = true, Name = "writer" };
            captureThread.Start();
            writerThread.Start();
        }

        public SessionWriter Writer { get { return writer; } }

        public void Enqueue(CaptureRequest r)
        {
            try { requests.Add(r); }
            catch (InvalidOperationException) { /* pipeline already closed */ }
        }

        /// <summary>Drains both queues, then builds the zip. Returns the zip path, or null if nothing was recorded.</summary>
        public string CompleteAndFinalize(DateTime? trimTrayAfter)
        {
            requests.CompleteAdding();
            captureThread.Join();
            writerThread.Join();
            return writer.Finalize(trimTrayAfter);
        }

        /// <summary>Processes everything queued and stops the threads without saving. Used to simulate a crash.</summary>
        public bool DrainWithoutFinalize(int timeoutMs)
        {
            requests.CompleteAdding();
            return captureThread.Join(timeoutMs) && writerThread.Join(timeoutMs);
        }

        private void CaptureLoop()
        {
            foreach (CaptureRequest r in requests.GetConsumingEnumerable())
            {
                CaptureResult res;
                try { res = Process(r); }
                catch (Exception ex)
                {
                    Log.Error("capture", ex);
                    res = new CaptureResult { Request = r, ScreenshotNote = "capture error" };
                }
                results.Add(res);
            }
            results.CompleteAdding();
        }

        private void WriterLoop()
        {
            foreach (CaptureResult res in results.GetConsumingEnumerable())
            {
                try { writer.Apply(res); }
                catch (Exception ex) { Log.Error("writer", ex); }
                finally { if (res.Image != null) res.Image.Dispose(); }
            }
        }

        public CaptureResult Process(CaptureRequest r)
        {
            var res = new CaptureResult { Request = r };
            IntPtr hwnd = r.Target;
            res.WindowTitle = NativeMethods.WindowText(hwnd);
            res.WindowClass = NativeMethods.ClassName(hwnd);
            res.Process = ProcessName(NativeMethods.ProcessIdOf(hwnd));
            res.Excluded = cfg.IsExcluded(res.Process, res.WindowTitle);

            Screen scr = r.PointBased || hwnd == IntPtr.Zero
                ? Screen.FromPoint(new Point(r.Pt.X, r.Pt.Y))
                : Screen.FromHandle(hwnd);
            res.MonitorBounds = scr.Bounds;
            res.MonitorIndex = Shots.IndexOf(scr);

            if (r.Screenshot)
            {
                if (res.Excluded)
                {
                    res.ScreenshotNote = "suppressed: excluded window";
                }
                else
                {
                    try
                    {
                        res.Image = Shots.Capture(scr.Bounds);
                        if (r.DrawMarker) Shots.Mark(res.Image, scr.Bounds, r);
                    }
                    catch (Exception ex)
                    {
                        // Happens on the secure desktop (UAC) or a locked workstation.
                        res.ScreenshotNote = "capture failed: " + ex.Message;
                    }
                }
            }

            if (!res.Excluded)
            {
                if (r.Kind == "click" || r.Kind == "drag")
                    res.Element = Uia.FromPoint(r.Pt, cfg.UiaTimeoutMs);
                else if (r.Kind == "typing" || r.Kind == "shortcut" || r.Kind == "key")
                    res.Element = Uia.Focused(cfg.UiaTimeoutMs);
            }
            return res;
        }

        private string ProcessName(uint pid)
        {
            if (pid == 0) return "";
            string name;
            if (processNames.TryGetValue(pid, out name)) return name;
            try
            {
                using (var p = System.Diagnostics.Process.GetProcessById((int)pid)) name = p.ProcessName;
            }
            catch { name = ""; }
            processNames[pid] = name;
            return name;
        }
    }

    internal static class Shots
    {
        public static Bitmap Capture(Rectangle bounds)
        {
            var bmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
            try
            {
                using (Graphics g = Graphics.FromImage(bmp))
                    g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
                return bmp;
            }
            catch
            {
                bmp.Dispose();
                throw;
            }
        }

        public static void Mark(Bitmap bmp, Rectangle bounds, CaptureRequest r)
        {
            int radius = Math.Max(14, bounds.Height / 60);
            float width = Math.Max(3f, radius / 4f);
            using (Graphics g = Graphics.FromImage(bmp))
            using (var outer = new Pen(Color.White, width + 4))
            using (var inner = new Pen(Color.FromArgb(230, 220, 30, 30), width))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var end = new Point(r.Pt.X - bounds.Left, r.Pt.Y - bounds.Top);
                if (r.Kind == "drag")
                {
                    var start = new Point(r.StartPt.X - bounds.Left, r.StartPt.Y - bounds.Top);
                    inner.DashStyle = DashStyle.Dash;
                    g.DrawLine(outer, start, end);
                    g.DrawLine(inner, start, end);
                    inner.DashStyle = DashStyle.Solid;
                    Ring(g, outer, inner, start, radius / 2);
                }
                Ring(g, outer, inner, end, radius);
            }
        }

        private static void Ring(Graphics g, Pen outer, Pen inner, Point c, int radius)
        {
            var rect = new Rectangle(c.X - radius, c.Y - radius, radius * 2, radius * 2);
            g.DrawEllipse(outer, rect);
            g.DrawEllipse(inner, rect);
        }

        public static int IndexOf(Screen scr)
        {
            Screen[] all = Screen.AllScreens;
            for (int i = 0; i < all.Length; i++)
                if (all[i].DeviceName == scr.DeviceName) return i + 1;
            return 0;
        }
    }

    internal static class Uia
    {
        public static ElementInfo FromPoint(NativeMethods.POINT pt, int timeoutMs)
        {
            var p = new System.Windows.Point(pt.X, pt.Y);
            return Run(() => AutomationElement.FromPoint(p), timeoutMs);
        }

        public static ElementInfo Focused(int timeoutMs)
        {
            return Run(() => AutomationElement.FocusedElement, timeoutMs);
        }

        // UI Automation calls can hang on an unresponsive app, so each one gets a deadline.
        private static ElementInfo Run(Func<AutomationElement> getter, int timeoutMs)
        {
            try
            {
                Task<ElementInfo> task = Task.Run(() =>
                {
                    AutomationElement el = getter();
                    if (el == null) return null;
                    AutomationElement.AutomationElementInformation c = el.Current;
                    string type = c.ControlType != null ? c.ControlType.ProgrammaticName : "";
                    if (type.StartsWith("ControlType.")) type = type.Substring(12);
                    return new ElementInfo
                    {
                        Name = Trim(c.Name, 120),
                        Type = type.ToLowerInvariant(),
                        AutomationId = Trim(c.AutomationId, 120),
                        ClassName = Trim(c.ClassName, 120),
                        IsPassword = c.IsPassword
                    };
                });
                return task.Wait(timeoutMs) ? task.Result : null;
            }
            catch (Exception ex)
            {
                Log.Write("UIA: " + ex.GetBaseException().Message);
                return null;
            }
        }

        private static string Trim(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length > max ? s.Substring(0, max) + "..." : s;
        }
    }
}
