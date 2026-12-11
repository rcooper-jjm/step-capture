# Step Capture

A replacement for Windows Steps Recorder (psr.exe), which Microsoft is deprecating. It runs in the notification area and, while recording, takes a screenshot for every click and logs what was clicked, where, and in which window. The output is a zip you can open in a browser or hand to the `psr-capture-extractor` skill for ticket notes and KB articles.

## Use it

1. Run `bin\StepCapture.exe`. A gray dot appears in the notification area.
2. Press **Ctrl+Alt+F9** (or left-click the tray icon) and enter a name for the recording, for example `Ticket-294514` or `Printer driver install`. Leave it blank to get `Recording-<date>-<time>`.
3. Work normally. The icon turns red while recording.
4. Press **Ctrl+Alt+F9** again to stop. The recording is saved to `%USERPROFILE%\TicketCaptures\<name>.zip`. Click the notification to open the folder.

| Hotkey | Action |
|---|---|
| Ctrl+Alt+F9 | Start recording / stop and save |
| Ctrl+Alt+F10 | Pause / resume (the icon turns orange with a pause sign) |
| Ctrl+Alt+F11 | Add a note at this point, with a screenshot |

Pause before you open anything sensitive that the exclusion list does not cover (see Privacy).

To start it at sign-in, put a shortcut to `StepCapture.exe` in `shell:startup`.

### Record the work in the right place

The zip is a working file, not a record. After each recording:

- Add the ticket notes and log time in **ConnectWise Manage** (the `psr-capture-extractor` and `ticket-notes-writer` skills draft them from the zip).
- If the steps become a how-to, write or update the KB article in **Hudu**, using redacted screenshots only.
- Delete the zip when the ticket is closed. It holds unredacted screenshots.

## What each step records

| Field | Example |
|---|---|
| Action | click, double-click, drag, scroll, typing, shortcut, key, note |
| Description | `Left click on 'Save' (button) in 'Untitled - Notepad'` |
| Window | Title, window class, process name |
| Element | UI Automation name, control type, automation ID (the thing under the cursor or with focus) |
| Cursor | Global coordinates and coordinates within the monitor, in physical pixels |
| Monitor | Which monitor, and its bounds |
| Screenshot | Only the monitor where the action happened, native resolution, click circled in red |

Merging, so the log reads like steps rather than raw input:

- A double-click updates the first click's step instead of making a second one.
- A button press and release more than a few pixels apart becomes a drag step with start and end points.
- A burst of mouse-wheel scrolling in one window is one step (no screenshot).
- A burst of typing is one "Keyboard input" step. Its screenshot is taken when you stop typing (1.5 seconds idle, or your next click or shortcut), so it shows the result.
- Shortcuts (Ctrl/Alt/Win + key) and Enter, Tab, Esc, F1-F12 are their own steps with screenshots.

## Output

`<name>.zip` contains:

- `steps.html`: open in a browser. Table of contents, then each step with its details and screenshot.
- `steps.json`: `{ "session": {...}, "steps": [...] }`, one object per step with the fields above. Format ID `step-capture/1`.
- `step-NNNN.jpg`: screenshots, named by step ID. IDs can skip numbers (merged or trimmed steps); the `Number` field is the display order.

While recording, data is written as it happens to `%LOCALAPPDATA%\StepCapture\sessions\<timestamp>-<name>\`. If the app or PC crashes, use **Recover unsaved recordings** in the tray menu to build the zip from that folder. The folder is deleted only after the zip is written and verified.

## Privacy

- **Typed characters are never recorded.** Only the fact that typing happened, and in which field. Fields that report themselves as password fields are labelled "password field".
- **Screenshots still show the screen**, including text you typed into normal fields, customer data, and anything else visible on that monitor. Treat every zip as sensitive and redact before sharing (the `psr-capture-extractor` skill does this).
- **Excluded windows:** clicks in password managers are logged as a step, but with no screenshot, no element name, and the title replaced with `[excluded window]`. The default list covers KeePass, Keeper, 1Password, Bitwarden, LastPass, Windows credential prompts, and any window whose title contains `Passwordstate` (which catches the PasswordState web UI in a browser tab). Title matching only works for the active tab, so a PasswordState tab in the background of a browser is not excluded once you switch away from it. Edit the list with **Edit settings** in the tray menu.
- Step Capture's own windows (the name prompt, note dialog, tray menu) are never recorded.
- Nothing leaves the machine. There is no network code.

## Settings

`bin\StepCapture.ini` is created on first run. Open it from the tray menu with **Edit settings**, then restart the app.

| Setting | Default | Notes |
|---|---|---|
| OutputFolder | `%USERPROFILE%\TicketCaptures` | Keep this out of OneDrive and other synced folders. |
| ImageFormat | `jpg` | `png` is sharper for text but often 5 to 10 times larger at 4K. |
| JpegQuality | `90` | 30 to 100. |
| TypingIdleMs | `1500` | Idle time that ends a typing burst. |
| UiaTimeoutMs | `500` | How long to wait for an app to describe the clicked element. |
| MaxSteps | `1000` | Recording pauses itself at this count. |
| ExcludeProcesses | password managers | Process names, comma separated. |
| ExcludeTitleContains | `Passwordstate`, ... | Case-insensitive substrings of window titles. |

## Known limits

- **Elevated windows:** when Step Capture is not running as administrator, Windows may block it from seeing input to, or reading elements of, elevated apps. Steps Recorder has the same limitation. Run Step Capture elevated when documenting admin tools.
- **UAC prompts and the lock screen** are on the secure desktop and cannot be captured. Those steps are logged with "capture failed".
- **Element names depend on the app.** Most Win32, WPF, UWP, and browser content report useful names. Some apps (custom-drawn or remote sessions such as RDP and ScreenConnect windows) report only a generic pane. Inside an RDP window you get the click position and screenshot, but no element detail.
- **Screenshot timing:** a click's screenshot is taken a few milliseconds after the button goes down, so it shows the screen just before the click takes effect. That matches Steps Recorder.
- Hotkeys are fixed (Ctrl+Alt+F9/F10/F11). If another app owns them, use the tray menu.

## Build

Uses the C# compiler that ships with Windows (.NET Framework 4.x). No SDK or install needed.

```powershell
.\build.ps1          # builds bin\StepCapture.exe
.\build.ps1 -Test    # builds, then runs the self-test (or double-click build.cmd)
```

The self-test (`StepCapture.exe --selftest <folder>`) runs the real capture, merge, save, zip, and crash-recovery path on synthetic events. It injects no mouse or keyboard input. It does take real screenshots of the current desktop; `build.ps1 -Test` deletes them afterwards.

## Removing it

Exit from the tray menu, then delete this folder, `%LOCALAPPDATA%\StepCapture`, and any startup shortcut. It makes no registry changes and installs no service.

## Layout

| File | Purpose |
|---|---|
| `src/Recorder.cs` | Low-level mouse and keyboard hooks, merging of double-clicks, drags, scrolls, typing |
| `src/Pipeline.cs` | Capture thread (window info, screenshot, UI Automation with timeout) and writer thread |
| `src/SessionWriter.cs` | Crash-safe step log, recovery, finalize to zip, HTML report |
| `src/TrayApp.cs` | Tray icon, menu, hotkeys, dialogs |
| `src/Config.cs` | `StepCapture.ini` parsing and exclusion rules |
| `src/Native.cs` | Win32 interop and logging |
| `src/Program.cs` | Entry point and self-test |
