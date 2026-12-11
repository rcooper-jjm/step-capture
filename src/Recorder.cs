using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace StepCapture
{
    /// <summary>
    /// Owns the low-level hooks. Runs on the UI thread. Callbacks do only cheap work (no window
    /// messages to other processes) and hand everything else to the pipeline, so input never lags.
    /// Typed characters are never stored: a typing burst becomes one "keyboard input" step.
    /// </summary>
    internal sealed class Recorder : IDisposable
    {
        private readonly Config cfg;
        private readonly uint ownPid = (uint)Process.GetCurrentProcess().Id;
        private readonly NativeMethods.LowLevelProc mouseProc;
        private readonly NativeMethods.LowLevelProc keyboardProc;
        private readonly Timer typingTimer;
        private readonly HashSet<uint> keysDown = new HashSet<uint>();

        private Pipeline pipeline;
        private IntPtr mouseHook = IntPtr.Zero;
        private IntPtr keyboardHook = IntPtr.Zero;
        private int nextId = 1;

        // Double-click detection
        private int lastDownId = -1;
        private int lastDownButton = -1;
        private NativeMethods.POINT lastDownPt;
        private uint lastDownTick;

        // Drag detection, per button
        private readonly NativeMethods.POINT[] downPt = new NativeMethods.POINT[3];
        private readonly bool[] downValid = new bool[3];

        // Coalescing
        private int typingId = -1;
        private IntPtr typingHwnd = IntPtr.Zero;
        private IntPtr scrollHwnd = IntPtr.Zero;
        private uint lastScrollTick;

        public event EventHandler StepLimitReached;

        public Recorder(Config cfg)
        {
            this.cfg = cfg;
            mouseProc = MouseCallback;       // kept in fields so the GC cannot collect the delegates
            keyboardProc = KeyboardCallback;
            typingTimer = new Timer { Interval = cfg.TypingIdleMs };
            typingTimer.Tick += delegate { FlushTyping(); };
        }

        public bool IsHooked { get { return mouseHook != IntPtr.Zero; } }

        public int StepCount { get { return nextId - 1; } }

        public void Begin(Pipeline p)
        {
            pipeline = p;
            nextId = 1;
            ResetState();
            Hook();
        }

        public void Hook()
        {
            if (IsHooked || pipeline == null) return;
            IntPtr mod = NativeMethods.GetModuleHandle(null);
            mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, mouseProc, mod, 0);
            keyboardHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, keyboardProc, mod, 0);
            if (mouseHook == IntPtr.Zero || keyboardHook == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                Unhook();
                throw new InvalidOperationException("Could not install input hooks (Win32 error " + err + ").");
            }
        }

        public void Unhook()
        {
            FlushTyping();
            if (mouseHook != IntPtr.Zero) NativeMethods.UnhookWindowsHookEx(mouseHook);
            if (keyboardHook != IntPtr.Zero) NativeMethods.UnhookWindowsHookEx(keyboardHook);
            mouseHook = IntPtr.Zero;
            keyboardHook = IntPtr.Zero;
            ResetState();
        }

        public void End()
        {
            Unhook();
            pipeline = null;
        }

        public void AddNote(string text)
        {
            if (pipeline == null) return;
            FlushTyping();
            Point cur = Cursor.Position;
            var pt = new NativeMethods.POINT { X = cur.X, Y = cur.Y };
            Push(new CaptureRequest
            {
                Id = nextId++,
                Kind = "note",
                Note = text,
                Pt = pt,
                PointBased = true,
                Target = NativeMethods.GetForegroundWindow(),
                Screenshot = true
            });
        }

        private void ResetState()
        {
            typingTimer.Stop();
            typingId = -1;
            typingHwnd = IntPtr.Zero;
            scrollHwnd = IntPtr.Zero;
            lastDownId = -1;
            keysDown.Clear();
            for (int i = 0; i < 3; i++) downValid[i] = false;
        }

        private void Push(CaptureRequest r)
        {
            if (pipeline == null) return;
            pipeline.Enqueue(r);
            if (r.Id > 0 && r.Id >= cfg.MaxSteps && StepLimitReached != null)
                StepLimitReached(this, EventArgs.Empty);
        }

        private bool IsOwn(IntPtr hwnd)
        {
            return hwnd != IntPtr.Zero && NativeMethods.ProcessIdOf(hwnd) == ownPid;
        }

        private void FlushTyping()
        {
            typingTimer.Stop();
            if (typingId < 0) return;
            Push(new CaptureRequest
            {
                Kind = "amend-typing-shot",
                AmendTargetId = typingId,
                Target = typingHwnd,
                Screenshot = true
            });
            typingId = -1;
            typingHwnd = IntPtr.Zero;
        }

        // ---------------- Mouse ----------------

        private IntPtr MouseCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && pipeline != null)
            {
                try
                {
                    var info = (NativeMethods.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(NativeMethods.MSLLHOOKSTRUCT));
                    HandleMouse(wParam.ToInt32(), info);
                }
                catch (Exception ex) { Log.Error("mouse hook", ex); }
            }
            return NativeMethods.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        private void HandleMouse(int msg, NativeMethods.MSLLHOOKSTRUCT info)
        {
            switch (msg)
            {
                case NativeMethods.WM_LBUTTONDOWN: ButtonDown(0, info); break;
                case NativeMethods.WM_RBUTTONDOWN: ButtonDown(1, info); break;
                case NativeMethods.WM_MBUTTONDOWN: ButtonDown(2, info); break;
                case NativeMethods.WM_LBUTTONUP: ButtonUp(0, info); break;
                case NativeMethods.WM_RBUTTONUP: ButtonUp(1, info); break;
                case NativeMethods.WM_MBUTTONUP: ButtonUp(2, info); break;
                case NativeMethods.WM_MOUSEWHEEL:
                case NativeMethods.WM_MOUSEHWHEEL:
                    Wheel(msg, info); break;
            }
        }

        private void ButtonDown(int button, NativeMethods.MSLLHOOKSTRUCT info)
        {
            IntPtr root = NativeMethods.RootWindowAt(info.pt);
            if (IsOwn(root)) return;
            FlushTyping();
            scrollHwnd = IntPtr.Zero;

            int cx = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXDOUBLECLK) / 2;
            int cy = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYDOUBLECLK) / 2;
            bool isDouble = lastDownId > 0 && button == lastDownButton &&
                            unchecked(info.time - lastDownTick) <= NativeMethods.GetDoubleClickTime() &&
                            Math.Abs(info.pt.X - lastDownPt.X) <= cx && Math.Abs(info.pt.Y - lastDownPt.Y) <= cy;

            downPt[button] = info.pt;
            downValid[button] = true;

            if (isDouble)
            {
                Push(new CaptureRequest { Kind = "amend-double", AmendTargetId = lastDownId });
                lastDownId = -1;   // a third click starts a new step
                return;
            }

            int id = nextId++;
            Push(new CaptureRequest
            {
                Id = id,
                Kind = "click",
                Button = button,
                Pt = info.pt,
                PointBased = true,
                DrawMarker = true,
                Target = root,
                Screenshot = true
            });
            lastDownId = id;
            lastDownButton = button;
            lastDownPt = info.pt;
            lastDownTick = info.time;
        }

        private void ButtonUp(int button, NativeMethods.MSLLHOOKSTRUCT info)
        {
            if (!downValid[button]) return;
            downValid[button] = false;
            NativeMethods.POINT start = downPt[button];
            int threshold = Math.Max(10, NativeMethods.GetSystemMetrics(NativeMethods.SM_CXDRAG) * 2);
            if (Math.Abs(info.pt.X - start.X) < threshold && Math.Abs(info.pt.Y - start.Y) < threshold) return;

            IntPtr root = NativeMethods.RootWindowAt(info.pt);
            if (IsOwn(root)) return;
            Push(new CaptureRequest
            {
                Id = nextId++,
                Kind = "drag",
                Button = button,
                Pt = info.pt,
                StartPt = start,
                PointBased = true,
                DrawMarker = true,
                Target = root,
                Screenshot = true
            });
            lastDownId = -1;
        }

        private void Wheel(int msg, NativeMethods.MSLLHOOKSTRUCT info)
        {
            IntPtr root = NativeMethods.RootWindowAt(info.pt);
            if (IsOwn(root)) return;
            if (root == scrollHwnd && unchecked(info.time - lastScrollTick) < 2000)
            {
                lastScrollTick = info.time;
                return;
            }
            FlushTyping();
            scrollHwnd = root;
            lastScrollTick = info.time;
            short delta = (short)(info.mouseData >> 16);
            string dir = msg == NativeMethods.WM_MOUSEHWHEEL ? (delta > 0 ? "right" : "left") : (delta > 0 ? "up" : "down");
            Push(new CaptureRequest
            {
                Id = nextId++,
                Kind = "scroll",
                Wheel = dir,
                Pt = info.pt,
                PointBased = true,
                Target = root,
                Screenshot = false
            });
        }

        // ---------------- Keyboard ----------------

        private IntPtr KeyboardCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && pipeline != null)
            {
                try
                {
                    var info = (NativeMethods.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(NativeMethods.KBDLLHOOKSTRUCT));
                    int msg = wParam.ToInt32();
                    if (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN) KeyDown(info);
                    else if (msg == NativeMethods.WM_KEYUP || msg == NativeMethods.WM_SYSKEYUP) keysDown.Remove(info.vkCode);
                }
                catch (Exception ex) { Log.Error("keyboard hook", ex); }
            }
            return NativeMethods.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        private static bool IsModifier(uint vk)
        {
            return vk == 0x10 || vk == 0x11 || vk == 0x12 || (vk >= 0xA0 && vk <= 0xA5) || vk == 0x5B || vk == 0x5C || vk == 0x14;
        }

        private static bool IsNamedKey(uint vk)
        {
            // Enter, Tab, Esc, F1-F12
            return vk == 0x0D || vk == 0x09 || vk == 0x1B || (vk >= 0x70 && vk <= 0x7B);
        }

        private void KeyDown(NativeMethods.KBDLLHOOKSTRUCT info)
        {
            uint vk = info.vkCode;
            if (IsModifier(vk)) return;
            bool repeat = !keysDown.Add(vk);

            IntPtr fg = NativeMethods.GetForegroundWindow();
            if (IsOwn(fg)) return;

            bool ctrl = NativeMethods.IsKeyDown(0x11);
            bool alt = NativeMethods.IsKeyDown(0x12);
            bool shift = NativeMethods.IsKeyDown(0x10);
            bool win = NativeMethods.IsKeyDown(0x5B) || NativeMethods.IsKeyDown(0x5C);

            // Our own hotkeys (Ctrl+Alt+F9/F10/F11) are not steps.
            if (ctrl && alt && !win && vk >= 0x78 && vk <= 0x7A) return;

            if (ctrl || alt || win)
            {
                if (repeat) return;
                FlushTyping();
                string combo = (ctrl ? "Ctrl+" : "") + (alt ? "Alt+" : "") + (shift ? "Shift+" : "") + (win ? "Win+" : "") + KeyName(info);
                Push(new CaptureRequest { Id = nextId++, Kind = "shortcut", KeyText = combo, Target = fg, Screenshot = true });
                return;
            }

            if (IsNamedKey(vk))
            {
                if (repeat) return;
                FlushTyping();
                Push(new CaptureRequest
                {
                    Id = nextId++,
                    Kind = "key",
                    KeyText = (shift ? "Shift+" : "") + KeyName(info),
                    Target = fg,
                    Screenshot = true
                });
                return;
            }

            // Any other key is part of a typing burst. Only the fact of typing is recorded.
            if (typingId < 0 || fg != typingHwnd)
            {
                FlushTyping();
                typingId = nextId++;
                typingHwnd = fg;
                Push(new CaptureRequest { Id = typingId, Kind = "typing", Target = fg, Screenshot = false });
            }
            typingTimer.Stop();
            typingTimer.Start();
        }

        private static string KeyName(NativeMethods.KBDLLHOOKSTRUCT info)
        {
            switch (info.vkCode)
            {
                case 0x0D: return "Enter";
                case 0x09: return "Tab";
                case 0x1B: return "Esc";
                case 0x20: return "Space";
            }
            if (info.vkCode >= 0x70 && info.vkCode <= 0x87) return "F" + (info.vkCode - 0x6F);
            var sb = new StringBuilder(64);
            int lParam = (int)(info.scanCode << 16) | ((info.flags & 1) != 0 ? 1 << 24 : 0);
            if (NativeMethods.GetKeyNameText(lParam, sb, sb.Capacity) > 0) return sb.ToString();
            return ((Keys)info.vkCode).ToString();
        }

        public void Dispose()
        {
            End();
            typingTimer.Dispose();
        }
    }
}
