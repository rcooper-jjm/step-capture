using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace StepCapture
{
    internal enum RecState { Idle, Recording, Paused, Saving }

    internal sealed class TrayApp : ApplicationContext
    {
        private const int HkToggle = 1, HkPause = 2, HkNote = 3;

        private readonly Config cfg;
        private readonly NotifyIcon tray;
        private readonly HotkeyWindow hotkeys;
        private readonly Recorder recorder;
        private readonly SynchronizationContext ui;
        private readonly Icon iconIdle, iconRec, iconPaused;
        private readonly ToolStripMenuItem miStart, miPause, miNote, miStop, miRecover;

        private RecState state = RecState.Idle;
        private Pipeline pipeline;
        private string sessionName;
        private string lastZip;
        private int pendingSaves;

        public TrayApp(Config cfg)
        {
            this.cfg = cfg;
            ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            iconIdle = MakeIcon(Color.FromArgb(120, 120, 120), false);
            iconRec = MakeIcon(Color.FromArgb(215, 30, 30), false);
            iconPaused = MakeIcon(Color.FromArgb(230, 160, 0), true);

            recorder = new Recorder(cfg);
            recorder.StepLimitReached += delegate
            {
                if (state != RecState.Recording) return;
                Pause();
                Balloon("Step limit reached", "Recording paused at " + cfg.MaxSteps + " steps. Stop to save, or resume to continue.", ToolTipIcon.Warning);
            };

            var menu = new ContextMenuStrip();
            miStart = new ToolStripMenuItem("Start recording...\tCtrl+Alt+F9", null, delegate { StartRecording(); });
            miPause = new ToolStripMenuItem("Pause\tCtrl+Alt+F10", null, delegate { TogglePause(); });
            miNote = new ToolStripMenuItem("Add note...\tCtrl+Alt+F11", null, delegate { AddNote(); });
            miStop = new ToolStripMenuItem("Stop and save\tCtrl+Alt+F9", null, delegate { StopRecording(true); });
            miRecover = new ToolStripMenuItem("Recover unsaved recordings", null, delegate { RecoverSessions(); });
            menu.Items.AddRange(new ToolStripItem[]
            {
                miStart, miPause, miNote, miStop, new ToolStripSeparator(),
                new ToolStripMenuItem("Open captures folder", null, delegate { OpenFolder(); }),
                new ToolStripMenuItem("Open last recording", null, delegate { OpenLast(); }),
                miRecover,
                new ToolStripMenuItem("Edit settings", null, delegate { EditSettings(); }),
                new ToolStripSeparator(),
                new ToolStripMenuItem("Exit", null, delegate { ExitApp(); })
            });

            tray = new NotifyIcon { ContextMenuStrip = menu, Visible = true };
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left && state == RecState.Idle) StartRecording(); };
            tray.BalloonTipClicked += delegate { OpenLast(); };

            hotkeys = new HotkeyWindow();
            hotkeys.Pressed += OnHotkey;
            uint mods = NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT;
            bool ok = hotkeys.Register(HkToggle, mods, 0x78) & hotkeys.Register(HkPause, mods, 0x79) & hotkeys.Register(HkNote, mods, 0x7A);

            UpdateUi();
            if (!ok)
                Balloon("Hotkeys unavailable", "Another app is using Ctrl+Alt+F9/F10/F11. Use the tray icon menu instead.", ToolTipIcon.Warning);
            else
                Balloon("Step Capture is ready", "Press Ctrl+Alt+F9 or click the tray icon to start recording.", ToolTipIcon.Info);

            if (Directory.Exists(SessionWriter.SessionsRoot) && Directory.GetDirectories(SessionWriter.SessionsRoot).Length > 0)
                Balloon("Unsaved recordings found", "Use 'Recover unsaved recordings' in the tray menu to save them.", ToolTipIcon.Warning);
        }

        private void OnHotkey(int id)
        {
            if (id == HkToggle)
            {
                if (state == RecState.Idle) StartRecording();
                else if (state == RecState.Recording || state == RecState.Paused) StopRecording(false);
            }
            else if (id == HkPause) TogglePause();
            else if (id == HkNote) AddNote();
        }

        private void StartRecording()
        {
            if (state != RecState.Idle) return;
            string name = InputForm.Prompt("Start recording", "Recording name (for example a ticket number or task):", "");
            if (name == null) return;
            name = name.Trim();
            if (name.Length == 0) name = "Recording-" + DateTime.Now.ToString("yyyyMMdd-HHmm");
            name = SessionWriter.SafeName(name);

            try
            {
                SessionWriter writer = SessionWriter.Create(cfg, name);
                pipeline = new Pipeline(cfg, writer);
                recorder.Begin(pipeline);
            }
            catch (Exception ex)
            {
                Log.Error("start", ex);
                recorder.End();
                if (pipeline != null) { try { pipeline.CompleteAndFinalize(null); } catch { } pipeline = null; }
                MessageBox.Show("Could not start recording: " + ex.Message, "Step Capture", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            sessionName = name;
            state = RecState.Recording;
            UpdateUi();
            Balloon("Recording " + name, "Every click is captured. Ctrl+Alt+F10 pauses, Ctrl+Alt+F9 stops and saves.", ToolTipIcon.Info);
        }

        private void TogglePause()
        {
            if (state == RecState.Recording) Pause();
            else if (state == RecState.Paused)
            {
                try { recorder.Hook(); }
                catch (Exception ex) { Log.Error("resume", ex); MessageBox.Show(ex.Message, "Step Capture"); return; }
                state = RecState.Recording;
                UpdateUi();
            }
        }

        private void Pause()
        {
            recorder.Unhook();
            state = RecState.Paused;
            UpdateUi();
        }

        private void AddNote()
        {
            if (state != RecState.Recording) return;
            string text = InputForm.Prompt("Add note", "Note for this point in the recording (do not include passwords):", "");
            if (string.IsNullOrWhiteSpace(text)) return;
            // Let the dialog disappear before the screenshot is taken.
            var t = new System.Windows.Forms.Timer { Interval = 300 };
            t.Tick += delegate { t.Stop(); t.Dispose(); if (state == RecState.Recording) recorder.AddNote(text.Trim()); };
            t.Start();
        }

        private void StopRecording(bool fromTrayMenu)
        {
            if (state != RecState.Recording && state != RecState.Paused) return;
            recorder.End();
            Pipeline p = pipeline;
            pipeline = null;
            string name = sessionName;
            DateTime? trim = fromTrayMenu ? DateTime.Now.AddSeconds(-15) : (DateTime?)null;
            state = RecState.Saving;
            UpdateUi();
            Interlocked.Increment(ref pendingSaves);

            Task.Run(() =>
            {
                string zip = null;
                Exception err = null;
                try { zip = p.CompleteAndFinalize(trim); }
                catch (Exception ex) { err = ex; Log.Error("finalize", ex); }
                ui.Post(delegate
                {
                    Interlocked.Decrement(ref pendingSaves);
                    state = RecState.Idle;
                    UpdateUi();
                    if (err != null)
                        Balloon("Save failed", err.Message + " Use 'Recover unsaved recordings' to retry.", ToolTipIcon.Error);
                    else if (zip == null)
                        Balloon("Nothing recorded", name + " had no steps, so no file was saved.", ToolTipIcon.Info);
                    else
                    {
                        lastZip = zip;
                        Balloon("Saved " + Path.GetFileName(zip), "Click here to open the folder.", ToolTipIcon.Info);
                    }
                }, null);
            });
        }

        private void RecoverSessions()
        {
            if (!Directory.Exists(SessionWriter.SessionsRoot)) { MessageBox.Show("There are no unsaved recordings.", "Step Capture"); return; }
            string active = pipeline != null ? pipeline.Writer.Folder : null;
            var folders = Directory.GetDirectories(SessionWriter.SessionsRoot)
                .Where(f => active == null || !string.Equals(Path.GetFullPath(f), Path.GetFullPath(active), StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (folders.Count == 0) { MessageBox.Show("There are no unsaved recordings.", "Step Capture"); return; }
            if (MessageBox.Show("Found " + folders.Count + " unsaved recording(s). Save them to " + cfg.ResolvedOutputFolder + " now?",
                    "Step Capture", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            miRecover.Enabled = false;
            Task.Run(() =>
            {
                int saved = 0, empty = 0, failed = 0;
                foreach (string f in folders)
                {
                    try
                    {
                        string zip = SessionWriter.Recover(cfg, f).Finalize(null);
                        if (zip == null) empty++; else { saved++; lastZip = zip; }
                    }
                    catch (Exception ex) { failed++; Log.Error("recover " + f, ex); }
                }
                ui.Post(delegate
                {
                    miRecover.Enabled = true;
                    Balloon("Recovery finished", saved + " saved, " + empty + " empty, " + failed + " failed." +
                        (failed > 0 ? " See StepCapture.log in %LOCALAPPDATA%\\StepCapture." : ""), failed > 0 ? ToolTipIcon.Warning : ToolTipIcon.Info);
                }, null);
            });
        }

        private void OpenFolder()
        {
            string dir = cfg.ResolvedOutputFolder;
            Directory.CreateDirectory(dir);
            Process.Start("explorer.exe", "\"" + dir + "\"");
        }

        private void OpenLast()
        {
            if (lastZip != null && File.Exists(lastZip)) Process.Start("explorer.exe", "/select,\"" + lastZip + "\"");
            else OpenFolder();
        }

        private void EditSettings()
        {
            if (cfg.FilePath != null && File.Exists(cfg.FilePath))
            {
                Process.Start("notepad.exe", "\"" + cfg.FilePath + "\"");
                Balloon("Settings", "Restart Step Capture after saving changes.", ToolTipIcon.Info);
            }
        }

        private void ExitApp()
        {
            if (state == RecState.Recording || state == RecState.Paused)
            {
                var answer = MessageBox.Show("A recording is in progress. Save it before exiting?", "Step Capture",
                    MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (answer == DialogResult.Cancel) return;
                recorder.End();
                if (answer == DialogResult.Yes)
                {
                    try { pipeline.CompleteAndFinalize(DateTime.Now.AddSeconds(-15)); }
                    catch (Exception ex) { Log.Error("finalize on exit", ex); }
                }
                // "No" leaves the working folder in place so it can be recovered later.
                pipeline = null;
            }
            if (pendingSaves > 0)
            {
                MessageBox.Show("A recording is still being saved. Try again in a few seconds.", "Step Capture");
                return;
            }
            recorder.Dispose();
            hotkeys.Dispose();
            tray.Visible = false;
            tray.Dispose();
            ExitThread();
        }

        private void UpdateUi()
        {
            miStart.Enabled = state == RecState.Idle;
            miPause.Enabled = state == RecState.Recording || state == RecState.Paused;
            miPause.Text = (state == RecState.Paused ? "Resume" : "Pause") + "\tCtrl+Alt+F10";
            miNote.Enabled = state == RecState.Recording;
            miStop.Enabled = state == RecState.Recording || state == RecState.Paused;
            switch (state)
            {
                case RecState.Recording: tray.Icon = iconRec; tray.Text = Clip("Step Capture: recording " + sessionName); break;
                case RecState.Paused: tray.Icon = iconPaused; tray.Text = Clip("Step Capture: paused " + sessionName); break;
                case RecState.Saving: tray.Icon = iconIdle; tray.Text = "Step Capture: saving..."; break;
                default: tray.Icon = iconIdle; tray.Text = "Step Capture: idle"; break;
            }
        }

        private static string Clip(string s)
        {
            return s.Length > 63 ? s.Substring(0, 63) : s; // NotifyIcon.Text limit
        }

        private void Balloon(string title, string text, ToolTipIcon icon)
        {
            tray.ShowBalloonTip(4000, title, text, icon);
        }

        private static Icon MakeIcon(Color color, bool paused)
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                using (var fill = new SolidBrush(color))
                using (var edge = new Pen(Color.White, 2))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.FillEllipse(fill, 3, 3, 26, 26);
                    g.DrawEllipse(edge, 3, 3, 26, 26);
                    if (paused)
                    {
                        g.FillRectangle(Brushes.White, 11, 10, 4, 12);
                        g.FillRectangle(Brushes.White, 18, 10, 4, 12);
                    }
                }
                IntPtr h = bmp.GetHicon();
                Icon icon = (Icon)Icon.FromHandle(h).Clone();
                NativeMethods.DestroyIcon(h);
                return icon;
            }
        }
    }

    internal sealed class HotkeyWindow : NativeWindow, IDisposable
    {
        private readonly System.Collections.Generic.List<int> ids = new System.Collections.Generic.List<int>();
        public event Action<int> Pressed;

        public HotkeyWindow()
        {
            CreateHandle(new CreateParams());
        }

        public bool Register(int id, uint mods, uint vk)
        {
            if (!NativeMethods.RegisterHotKey(Handle, id, mods, vk)) return false;
            ids.Add(id);
            return true;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == NativeMethods.WM_HOTKEY && Pressed != null) Pressed(m.WParam.ToInt32());
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            foreach (int id in ids) NativeMethods.UnregisterHotKey(Handle, id);
            ids.Clear();
            DestroyHandle();
        }
    }

    internal sealed class InputForm : Form
    {
        private readonly TextBox box;

        private InputForm(string title, string label, string value)
        {
            Text = title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = true;
            TopMost = true;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.None;
            Font = SystemFonts.MessageBoxFont;

            // Lay out from the font height, not fixed pixels, so the dialog is right at any DPI.
            int u = Font.Height;                    // one text line
            int pad = u;                            // outer margin
            int width = Math.Max(u * 26, TextRenderer.MeasureText(label, Font).Width + 8);
            int buttonH = u * 2;                    // about double the old fixed 23 px height
            int buttonW = Math.Max(u * 6, TextRenderer.MeasureText("Cancel", Font).Width + u * 2);

            var lbl = new Label { Text = label, Left = pad, Top = pad, Width = width, Height = u + 4, AutoSize = false };
            box = new TextBox { Left = pad, Top = lbl.Bottom + u / 2, Width = width, Text = value };
            int buttonTop = box.Bottom + u;
            var cancel = new Button
            {
                Text = "Cancel", DialogResult = DialogResult.Cancel,
                Width = buttonW, Height = buttonH, Top = buttonTop, Left = pad + width - buttonW
            };
            var ok = new Button
            {
                Text = "OK", DialogResult = DialogResult.OK,
                Width = buttonW, Height = buttonH, Top = buttonTop, Left = cancel.Left - buttonW - u / 2
            };
            ClientSize = new Size(width + pad * 2, buttonTop + buttonH + pad);
            Controls.AddRange(new Control[] { lbl, box, ok, cancel });
            AcceptButton = ok;
            CancelButton = cancel;
            Shown += delegate { Activate(); box.Focus(); box.SelectionStart = box.Text.Length; };
        }

        public static string Prompt(string title, string label, string value)
        {
            using (var f = new InputForm(title, label, value))
                return f.ShowDialog() == DialogResult.OK ? f.box.Text : null;
        }
    }
}
