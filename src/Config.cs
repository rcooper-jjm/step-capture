using System;
using System.Collections.Generic;
using System.IO;

namespace StepCapture
{
    internal sealed class Config
    {
        public string FilePath;
        public string OutputFolder = @"%USERPROFILE%\TicketCaptures";
        public string ImageFormat = "jpg";
        public int JpegQuality = 90;
        public int TypingIdleMs = 1500;
        public int UiaTimeoutMs = 500;
        public int MaxSteps = 1000;
        public List<string> ExcludeProcesses = new List<string>();
        public List<string> ExcludeTitleContains = new List<string>();

        private const string DefaultText =
@"# Step Capture settings. Lines starting with # are comments.
# Changes take effect the next time Step Capture starts.

# Where finished recordings (zip files) are saved.
OutputFolder=%USERPROFILE%\TicketCaptures

# jpg (smaller) or png (sharper text, much larger).
ImageFormat=jpg
JpegQuality=90

# A burst of typing becomes one step after this many idle milliseconds.
TypingIdleMs=1500

# How long to wait for a window to describe the clicked element.
UiaTimeoutMs=500

# Recording pauses itself after this many steps.
MaxSteps=1000

# Windows from these processes are logged, but never screenshotted or inspected.
# Process names without .exe, comma separated, not case sensitive.
ExcludeProcesses=KeePass,KeePassXC,keeper,KeeperPasswordManager,1Password,Bitwarden,LastPass,CredentialUIBroker

# Windows whose title contains any of these are handled the same way.
# Browser windows put the active tab's title here, which is how web vaults are caught.
ExcludeTitleContains=Passwordstate,Keeper Vault,Keeper Security,1Password,Bitwarden,LastPass,KeePass
";

        public string ResolvedOutputFolder
        {
            get { return Environment.ExpandEnvironmentVariables(OutputFolder); }
        }

        public string ImageExtension
        {
            get { return ImageFormat == "png" ? "png" : "jpg"; }
        }

        public static Config Load()
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "StepCapture.ini");
            if (!File.Exists(path))
            {
                try { File.WriteAllText(path, DefaultText); }
                catch (Exception ex) { Log.Error("write default config", ex); }
            }

            var cfg = File.Exists(path) ? Parse(File.ReadAllLines(path)) : Parse(DefaultText.Split('\n'));
            cfg.FilePath = path;
            return cfg;
        }

        public static Config Parse(IEnumerable<string> lines)
        {
            var cfg = new Config();
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                string val = line.Substring(eq + 1).Trim();
                switch (key)
                {
                    case "outputfolder": cfg.OutputFolder = val; break;
                    case "imageformat": cfg.ImageFormat = val.ToLowerInvariant() == "png" ? "png" : "jpg"; break;
                    case "jpegquality": cfg.JpegQuality = Clamp(ParseInt(val, 90), 30, 100); break;
                    case "typingidlems": cfg.TypingIdleMs = Clamp(ParseInt(val, 1500), 300, 10000); break;
                    case "uiatimeoutms": cfg.UiaTimeoutMs = Clamp(ParseInt(val, 500), 50, 5000); break;
                    case "maxsteps": cfg.MaxSteps = Clamp(ParseInt(val, 1000), 10, 100000); break;
                    case "excludeprocesses": cfg.ExcludeProcesses = SplitList(val); break;
                    case "excludetitlecontains": cfg.ExcludeTitleContains = SplitList(val); break;
                }
            }
            return cfg;
        }

        public bool IsExcluded(string processName, string windowTitle)
        {
            if (!string.IsNullOrEmpty(processName))
            {
                foreach (string p in ExcludeProcesses)
                    if (string.Equals(p, processName, StringComparison.OrdinalIgnoreCase)) return true;
            }
            if (!string.IsNullOrEmpty(windowTitle))
            {
                foreach (string t in ExcludeTitleContains)
                    if (windowTitle.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        private static List<string> SplitList(string val)
        {
            var list = new List<string>();
            foreach (string part in val.Split(','))
            {
                string p = part.Trim();
                if (p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) p = p.Substring(0, p.Length - 4);
                if (p.Length > 0) list.Add(p);
            }
            return list;
        }

        private static int ParseInt(string s, int fallback)
        {
            int v;
            return int.TryParse(s, out v) ? v : fallback;
        }

        private static int Clamp(int v, int lo, int hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }
    }
}
