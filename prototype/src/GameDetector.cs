// GameDetector.cs -- decides whether the focused window is a game (or a launcher /
// anti-cheat overlay), in which case KeyFlow must never auto-correct.
//
// Two independent mechanisms:
//   (a) process-name patterns (built-in list + user list in config.gameProcesses),
//       e.g. steam*, epicgameslauncher, easyanticheat*, vgtray, retroarch, ...
//   (b) fullscreen heuristic: the window covers the whole monitor, has no WS_CAPTION
//       and its process is not in the browser whitelist and not explorer (so F11 in
//       a browser or the desktop never switches auto-correction off).
//
// The window probe is abstracted by IWindowProbe so --selftest can run all cases
// without real games (see FakeWindowProbe in SelfTest.cs).
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace KeyFlow
{
    public sealed class WindowInfo
    {
        public IntPtr Hwnd;
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int MonitorLeft;
        public int MonitorTop;
        public int MonitorRight;
        public int MonitorBottom;
        public bool HasCaption;
        public bool Visible;

        public int Width { get { return Right - Left; } }
        public int Height { get { return Bottom - Top; } }
        public int MonitorWidth { get { return MonitorRight - MonitorLeft; } }
        public int MonitorHeight { get { return MonitorBottom - MonitorTop; } }
    }

    public interface IWindowProbe
    {
        /// <summary>Describe a window, or return null when it cannot be inspected.</summary>
        WindowInfo Describe(IntPtr hwnd);
    }

    public sealed class Win32WindowProbe : IWindowProbe
    {
        public WindowInfo Describe(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return null;
            try
            {
                Native.RECT rect;
                if (!Native.GetWindowRect(hwnd, out rect)) return null;

                IntPtr monitor = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
                if (monitor == IntPtr.Zero) return null;
                Native.MONITORINFO mi = new Native.MONITORINFO();
                mi.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO));
                if (!Native.GetMonitorInfo(monitor, ref mi)) return null;

                int style = Native.GetWindowLong(hwnd, Native.GWL_STYLE);
                WindowInfo wi = new WindowInfo();
                wi.Hwnd = hwnd;
                wi.Left = rect.Left;
                wi.Top = rect.Top;
                wi.Right = rect.Right;
                wi.Bottom = rect.Bottom;
                wi.MonitorLeft = mi.rcMonitor.Left;
                wi.MonitorTop = mi.rcMonitor.Top;
                wi.MonitorRight = mi.rcMonitor.Right;
                wi.MonitorBottom = mi.rcMonitor.Bottom;
                wi.HasCaption = (style & Native.WS_CAPTION) == Native.WS_CAPTION;
                wi.Visible = Native.IsWindowVisible(hwnd);
                return wi;
            }
            catch
            {
                return null;
            }
        }
    }

    public sealed class GameDetector
    {
        // Well-known game clients, launchers, overlays and anti-cheat services. A
        // trailing '*' means "prefix match"; matching is case-insensitive and ignores
        // a trailing ".exe".
        public static readonly string[] BuiltInGamePatterns = new string[]
        {
            "steam*", "steamwebhelper", "gameoverlayui", "epicgameslauncher",
            "galaxyclient", "goggalaxy", "gog galaxy", "battle.net", "blizzard",
            "origin", "eadesktop", "ealauncher", "uplay", "ubisoftconnect",
            "riotclient*", "riotclientservices", "leagueclient", "vgtray", "vgc",
            "easyanticheat*", "battleye", "beclient", "beservice", "besgame",
            "anticheatexpert", "playnite", "retroarch", "wgc",
        };

        // Never treated as fullscreen games even if they cover the monitor.
        public static readonly string[] BuiltInBrowserWhitelist = new string[]
        {
            "chrome", "firefox", "msedge", "opera", "brave", "vivaldi", "yandex",
            "iexplore", "chromium", "thorium", "waterfox", "librewolf",
            "firefoxdeveloperedition", "microsoftedge",
        };

        private static readonly string[] NeverGames = new string[] { "explorer", "progman" };

        private readonly AppConfig _config;
        private readonly IWindowProbe _probe;
        private readonly HashSet<string> _loggedProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public GameDetector(AppConfig config, IWindowProbe probe)
        {
            if (config == null) throw new ArgumentNullException("config");
            _config = config;
            _probe = probe ?? new Win32WindowProbe();
        }

        public AppConfig Config { get { return _config; } }

        public static string NormalizeProcessName(string name)
        {
            if (name == null) return null;
            string p = name.Trim().ToLowerInvariant();
            if (p.EndsWith(".exe", StringComparison.Ordinal)) p = p.Substring(0, p.Length - 4);
            if (p.Length == 0) return null;
            return p;
        }

        public static bool MatchesPattern(string processName, string pattern)
        {
            string proc = NormalizeProcessName(processName);
            if (proc == null || pattern == null) return false;
            string pat = pattern.Trim().ToLowerInvariant();
            if (pat.EndsWith("*", StringComparison.Ordinal))
            {
                string prefix = pat.Substring(0, pat.Length - 1);
                if (prefix.Length == 0) return false;
                return proc.StartsWith(prefix, StringComparison.Ordinal);
            }
            return proc == NormalizeProcessName(pat);
        }

        public static bool MatchesAny(string processName, IList<string> patterns)
        {
            if (patterns == null) return false;
            for (int i = 0; i < patterns.Count; i++)
                if (MatchesPattern(processName, patterns[i])) return true;
            return false;
        }

        public bool IsManualGame(string processName)
        {
            return MatchesAny(processName, _config.GameProcesses);
        }

        public bool IsBrowser(string processName)
        {
            if (MatchesAny(processName, _config.BrowserWhitelist)) return true;
            return MatchesAny(processName, BuiltInBrowserWhitelist);
        }

        public static bool IsNeverGame(string processName)
        {
            return MatchesAny(processName, NeverGames);
        }

        /// <summary>True when the focused window must be treated as a game (no auto-correction).</summary>
        public bool IsGame(IntPtr hwnd, string processName, out string reason)
        {
            reason = null;
            if (!_config.GameAutoDetect) return false;

            string proc = NormalizeProcessName(processName);
            if (proc == null) return false;

            if (MatchesAny(proc, _config.GameProcesses))
            {
                reason = "manual game list";
                return true;
            }
            if (MatchesAny(proc, BuiltInGamePatterns))
            {
                reason = "known game/launcher/anti-cheat process";
                return true;
            }
            if (!_config.GameFullscreenHeuristic) return false;
            if (IsBrowser(proc) || IsNeverGame(proc)) return false;

            WindowInfo wi = _probe.Describe(hwnd);
            if (wi == null) return false;
            if (!wi.Visible) return false;
            if (wi.HasCaption) return false;
            if (!CoversMonitor(wi)) return false;

            reason = "fullscreen borderless window " + wi.Width + "x" + wi.Height
                     + " on monitor " + wi.MonitorWidth + "x" + wi.MonitorHeight;
            return true;
        }

        public static bool CoversMonitor(WindowInfo wi)
        {
            if (wi == null) return false;
            const int tolerance = 2;
            return wi.Left <= wi.MonitorLeft + tolerance
                && wi.Top <= wi.MonitorTop + tolerance
                && wi.Right >= wi.MonitorRight - tolerance
                && wi.Bottom >= wi.MonitorBottom - tolerance;
        }

        /// <summary>True exactly once per process name; used to log game detection only once.</summary>
        public bool ShouldLogOnce(string processName)
        {
            string proc = NormalizeProcessName(processName);
            if (proc == null) return false;
            return _loggedProcesses.Add(proc);
        }

        public void ResetLogState()
        {
            _loggedProcesses.Clear();
        }
    }
}
