// Config.cs -- persisted settings in %APPDATA%\KeyFlow\config.json (or --config path).
// Schema version 6 (v0.8): user word dictionary (userWords / learnedWords) and
// learningEnabled. Schema version 3 (v0.3): double Left Shift is a layout toggle for
// the last segment. Old v2 keys (undoEnabled / undoDoubleShiftWindowMs / undoTimeoutMs)
// are still READ for migration but never written again.
//
// Schema version 7 (v0.9): UI Automation context gating -- uiaEnabled (true),
// uiaGating ("password" | "full" | "off") and uiaTimeoutMs (80). The v6 -> v7
// migration only adds defaults; uiaGating="password" with UIA unavailable keeps
// the exact 0.8.1 behavior (see UiaContext.cs).
//
// Schema version 8 (v0.10): single letters became convertible when only the other layout
// has a frequent single-letter word; the v7 -> v8 migration lowers only the old default
// autoMinLetters (2) to 1.
//
// Schema version 9 (v0.11): fixStuckShift (normalize "SLovo" -> "Slovo" on a terminator)
// and hotkeyAddWord ("Ctrl+Shift+3": add the selection / the last word to userWords).
// The v8 -> v9 migration only adds defaults; all older settings are preserved.
//
// Schema version 10 (v0.12): hotkeyCycleCase ("Ctrl+Shift+4": cycle the case of the
// selected text), substitutionsEnabled / substitutions[] / substitutionMarker (text
// expansion templates, see Substitutions.cs).  The v9 -> v10 migration only adds
// defaults; every older setting is preserved.
//
// Schema version 11 (v0.15): redactText (true by default) -- log lines replace every
// quoted word with <redacted:N>, so app/layout/diff/reason/lengths stay but typed text
// is not written to disk in clear. The v10 -> v11 migration only adds the default;
// logDecisions itself is preserved (new installs default to false).
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace KeyFlow
{
    public sealed class AppConfig
    {
        public const string ModeMonitor = "monitor";
        public const string ModeActive = "active";
        public const int SchemaVersion = 11;

        // ---- v0.9: UI Automation context gating (see UiaContext.cs) ----
        /// <summary>uiaGating=password: only password fields are protected.</summary>
        public const string UiaGatingPassword = "password";
        /// <summary>uiaGating=full: additionally no conversion in non-editable controls.</summary>
        public const string UiaGatingFull = "full";
        /// <summary>uiaGating=off: the probe is never called at all.</summary>
        public const string UiaGatingOff = "off";
        /// <summary>Default hard timeout for one UI Automation query (ms).</summary>
        public const int DefaultUiaTimeoutMs = 80;

        public int Version = SchemaVersion;
        /// <summary>True when the loaded file used an older schema and should be re-saved.</summary>
        public bool WasMigrated = false;
        public bool Enabled = true;
        public string Mode = ModeMonitor;           // monitor (safe, no input) | active
        public int AutoMinLetters = 1;
        public double[] Thresholds = new double[] { 0.0, 1.0, 2.12, 2.0, 0.0, 0.0 };
        public double OovPenalty = -1.0;
        public bool UseWordDictionary = true;
        public bool HotkeysEnabled = true;
        public string HotkeyLastWord = "Ctrl+Shift+1";
        public string HotkeySelection = "Ctrl+Shift+2";
        /// <summary>v0.11: add the selected text (or the last word) to userWords.</summary>
        public string HotkeyAddWord = "Ctrl+Shift+3";
        public bool AllowHotkeysInMonitor = false;
        public List<string> ExcludedProcesses = new List<string>();
        public bool Autostart = false;
        /// <summary>v0.15: new installs do not write a word log unless asked to.</summary>
        public bool LogDecisions = false;
        /// <summary>v0.15: hide quoted text fragments in log lines (schema v11, default true).</summary>
        public bool RedactText = true;
        public int MaxAutoRetypeLength = 40;
        public bool EvaluateOnPunctuation = true;
        public bool Silent = false;

        // ---- v0.8: user word dictionary + learning from corrections ----
        /// <summary>Words that must never be auto-converted (lowercase, trimmed).</summary>
        public List<string> UserWords = new List<string>();
        /// <summary>Words learned automatically when the user undoes an auto-correction.</summary>
        public List<string> LearnedWords = new List<string>();
        public bool LearningEnabled = true;
        /// <summary>v0.11: normalize a "SLovo" (stuck Shift) typo to "Slovo" on a terminator.</summary>
        public bool FixStuckShift = true;

        // ---- v0.12: selection case cycling + text-expansion substitutions ----
        /// <summary>v0.12: cycle the case of the selected text (Ctrl+C / Ctrl+V, no layout change).</summary>
        public string HotkeyCycleCase = "Ctrl+Shift+4";
        /// <summary>v0.12: master switch for the substitution templates.</summary>
        public bool SubstitutionsEnabled = true;
        /// <summary>v0.12: trigger -> replacement rules (config key substitutions[]).</summary>
        public List<SubstitutionRule> SubstitutionRules = new List<SubstitutionRule>();
        /// <summary>v0.12: character that marks the caret position inside a replacement ("|").</summary>
        public string SubstitutionMarker = Substitutions.DefaultMarker;

        // ---- v0.9: UI Automation context gating ----
        /// <summary>Master switch for the UI Automation context probe.</summary>
        public bool UiaEnabled = true;
        /// <summary>"password" (default), "full" (also non-editable controls) or "off".</summary>
        public string UiaGating = UiaGatingPassword;
        /// <summary>Hard timeout for one UIA query; the hook never waits for UIA either way.</summary>
        public int UiaTimeoutMs = DefaultUiaTimeoutMs;

        // ---- v0.3: double Left Shift = layout toggle of the last segment ----
        public bool DoubleShiftConvertEnabled = true;
        public int DoubleShiftWindowMs = 400;
        public int SegmentConvertTimeoutMs = 60000;

        // ---- v0.5: full hook unload while a game is in focus / manual pause ----
        public bool PauseHookInGames = true;
        public int PauseHookInGamesPollMs = 500;
        public bool ManualPaused = false;

        // ---- v0.2: game auto-detection ----
        public bool GameAutoDetect = true;
        public bool GameFullscreenHeuristic = true;
        public List<string> GameProcesses = new List<string>();
        public List<string> BrowserWhitelist = new List<string>(new string[]
        {
            "chrome", "firefox", "msedge", "opera", "brave", "vivaldi", "yandex",
            "iexplore", "chromium", "thorium", "waterfox", "librewolf",
        });

        // ------------------------------------------------------------------
        //  paths
        // ------------------------------------------------------------------
        /// <summary>Set from --config; when null the default %APPDATA%\KeyFlow\config.json is used.</summary>
        public static string ConfigFilePath;

        public static string ConfigDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KeyFlow"); }
        }

        public static string ConfigPath { get { return Path.Combine(ConfigDir, "config.json"); } }

        /// <summary>Config file the running instance reads/writes (honours --config).</summary>
        public static string EffectiveConfigPath
        {
            get { return string.IsNullOrEmpty(ConfigFilePath) ? ConfigPath : ConfigFilePath; }
        }

        public static string LogPathValue { get { return Path.Combine(ConfigDir, "keyflow.log"); } }

        public static string AppDir
        {
            get { return AppDomain.CurrentDomain.BaseDirectory; }
        }

        public static string ResolveModelPath(string explicitPath)
        {
            if (!string.IsNullOrEmpty(explicitPath)) return explicitPath;
            string[] candidates = new string[]
            {
                Path.Combine(AppDir, "model", "model.bin"),
                Path.Combine(AppDir, "..", "model", "model.bin"),
                Path.Combine(AppDir, "..", "..", "model", "model.bin"),
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                string abs = Path.GetFullPath(candidates[i]);
                if (File.Exists(abs) || File.Exists(abs + ".gz")) return abs;
            }
            return Path.GetFullPath(candidates[1]);
        }

        public static string ResolveTestDataDir()
        {
            string[] candidates = new string[]
            {
                Path.Combine(AppDir, "testdata"),
                Path.Combine(AppDir, "..", "testdata"),
                Path.Combine(AppDir, "..", "..", "testdata"),
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                string abs = Path.GetFullPath(candidates[i]);
                if (Directory.Exists(abs)) return abs;
            }
            return Path.GetFullPath(candidates[1]);
        }

        // ------------------------------------------------------------------
        public AppConfig Clone()
        {
            AppConfig c = new AppConfig();
            c.CopyFrom(this);
            return c;
        }

        public void CopyFrom(AppConfig other)
        {
            if (other == null) return;
            Version = other.Version;
            Enabled = other.Enabled;
            Mode = other.Mode;
            AutoMinLetters = other.AutoMinLetters;
            Thresholds = (double[])other.Thresholds.Clone();
            OovPenalty = other.OovPenalty;
            UseWordDictionary = other.UseWordDictionary;
            HotkeysEnabled = other.HotkeysEnabled;
            HotkeyLastWord = other.HotkeyLastWord;
            HotkeySelection = other.HotkeySelection;
            HotkeyAddWord = other.HotkeyAddWord;
            HotkeyCycleCase = other.HotkeyCycleCase;
            AllowHotkeysInMonitor = other.AllowHotkeysInMonitor;
            ExcludedProcesses = new List<string>(other.ExcludedProcesses);
            Autostart = other.Autostart;
            LogDecisions = other.LogDecisions;
            RedactText = other.RedactText;
            MaxAutoRetypeLength = other.MaxAutoRetypeLength;
            EvaluateOnPunctuation = other.EvaluateOnPunctuation;
            Silent = other.Silent;
            DoubleShiftConvertEnabled = other.DoubleShiftConvertEnabled;
            DoubleShiftWindowMs = other.DoubleShiftWindowMs;
            SegmentConvertTimeoutMs = other.SegmentConvertTimeoutMs;
            PauseHookInGames = other.PauseHookInGames;
            PauseHookInGamesPollMs = other.PauseHookInGamesPollMs;
            ManualPaused = other.ManualPaused;
            GameAutoDetect = other.GameAutoDetect;
            GameFullscreenHeuristic = other.GameFullscreenHeuristic;
            GameProcesses = new List<string>(other.GameProcesses);
            BrowserWhitelist = new List<string>(other.BrowserWhitelist);
            UserWords = new List<string>(other.UserWords);
            LearnedWords = new List<string>(other.LearnedWords);
            LearningEnabled = other.LearningEnabled;
            FixStuckShift = other.FixStuckShift;
            SubstitutionsEnabled = other.SubstitutionsEnabled;
            SubstitutionRules = CloneSubstitutionRules(other.SubstitutionRules);
            SubstitutionMarker = other.SubstitutionMarker;
            UiaEnabled = other.UiaEnabled;
            UiaGating = other.UiaGating;
            UiaTimeoutMs = other.UiaTimeoutMs;
            Normalize();
        }

        public void Normalize()
        {
            if (Mode != ModeActive) Mode = ModeMonitor;
            if (Version < SchemaVersion) Version = SchemaVersion;
            if (AutoMinLetters < 1) AutoMinLetters = 1;
            if (AutoMinLetters > 6) AutoMinLetters = 6;
            if (Thresholds == null || Thresholds.Length != 6)
            {
                double[] fixedThresholds = new double[] { 0.0, 1.0, 2.12, 2.0, 0.0, 0.0 };
                if (Thresholds != null)
                {
                    for (int i = 0; i < Thresholds.Length && i < 6; i++) fixedThresholds[i] = Thresholds[i];
                }
                Thresholds = fixedThresholds;
            }
            for (int i = 0; i < Thresholds.Length; i++)
            {
                if (Thresholds[i] < -5.0) Thresholds[i] = -5.0;
                if (Thresholds[i] > 10.0) Thresholds[i] = 10.0;
            }
            if (OovPenalty > 0) OovPenalty = 0;
            if (OovPenalty < -12) OovPenalty = -12;
            if (MaxAutoRetypeLength < 1) MaxAutoRetypeLength = 1;
            if (MaxAutoRetypeLength > 120) MaxAutoRetypeLength = 120;
            if (ExcludedProcesses == null) ExcludedProcesses = new List<string>();
            ExcludedProcesses = CleanProcessList(ExcludedProcesses);
            if (HotkeyLastWord == null) HotkeyLastWord = "Ctrl+Shift+1";
            if (HotkeySelection == null) HotkeySelection = "Ctrl+Shift+2";
            if (string.IsNullOrEmpty(HotkeyAddWord)) HotkeyAddWord = "Ctrl+Shift+3";
            HotkeyAddWord = HotkeyAddWord.Trim();
            if (string.IsNullOrEmpty(HotkeyCycleCase)) HotkeyCycleCase = "Ctrl+Shift+4";
            HotkeyCycleCase = HotkeyCycleCase.Trim();

            // v0.12: substitution templates (normalized in place so the list instance is live)
            if (SubstitutionRules == null) SubstitutionRules = new List<SubstitutionRule>();
            List<SubstitutionRule> cleanRules = Substitutions.NormalizeRules(SubstitutionRules);
            if (!SameSubstitutionRules(SubstitutionRules, cleanRules))
            {
                SubstitutionRules.Clear();
                for (int i = 0; i < cleanRules.Count; i++) SubstitutionRules.Add(cleanRules[i]);
            }
            SubstitutionMarker = Substitutions.NormalizeMarker(SubstitutionMarker);

            // v0.3 settings
            if (DoubleShiftWindowMs < 100) DoubleShiftWindowMs = 100;
            if (DoubleShiftWindowMs > 2000) DoubleShiftWindowMs = 2000;
            if (SegmentConvertTimeoutMs < 1000) SegmentConvertTimeoutMs = 1000;
            if (SegmentConvertTimeoutMs > 3600000) SegmentConvertTimeoutMs = 3600000;
            if (PauseHookInGamesPollMs < 100) PauseHookInGamesPollMs = 100;
            if (PauseHookInGamesPollMs > 5000) PauseHookInGamesPollMs = 5000;

            // v0.8 settings: user word dictionary (normalized to lowercase+trim, deduped)
            if (UserWords == null) UserWords = new List<string>();
            if (LearnedWords == null) LearnedWords = new List<string>();
            UserWords = CleanWordList(UserWords, WordDictionary.MaxUserWords);
            LearnedWords = CleanWordList(LearnedWords, WordDictionary.MaxLearnedWords);

            // v0.9 settings: unknown gating values fall back to the safe "password" mode
            if (UiaGating == null) UiaGating = UiaGatingPassword;
            UiaGating = UiaGating.Trim().ToLowerInvariant();
            if (UiaGating != UiaGatingPassword && UiaGating != UiaGatingFull && UiaGating != UiaGatingOff)
                UiaGating = UiaGatingPassword;
            if (UiaTimeoutMs < Win32UiaContextProbe.MinTimeoutMs) UiaTimeoutMs = Win32UiaContextProbe.MinTimeoutMs;
            if (UiaTimeoutMs > Win32UiaContextProbe.MaxTimeoutMs) UiaTimeoutMs = Win32UiaContextProbe.MaxTimeoutMs;

            // v0.2 settings
            GameProcesses = CleanProcessList(GameProcesses);
            BrowserWhitelist = CleanProcessList(BrowserWhitelist);
            if (BrowserWhitelist.Count == 0)
            {
                BrowserWhitelist = new List<string>(new string[]
                {
                    "chrome", "firefox", "msedge", "opera", "brave", "vivaldi", "yandex",
                });
            }
        }

        /// <summary>Normalize/trim/dedupe one word list, dropping empty and over-long entries.
        /// The list INSTANCE is preserved (mutated in place): the detector holds a reference to
        /// the same list, and Save() -> Normalize() happens after every learned word.</summary>
        private static List<string> CleanWordList(List<string> input, int maxCount)
        {
            if (input == null) return new List<string>();
            List<string> clean = new List<string>();
            for (int i = 0; i < input.Count; i++)
            {
                string w = WordDictionary.Normalize(input[i]);
                if (w.Length == 0 || w.Length > WordDictionary.MaxWordLength) continue;
                bool dup = false;
                for (int j = 0; j < clean.Count; j++)
                    if (string.Equals(clean[j], w, StringComparison.Ordinal)) { dup = true; break; }
                if (dup) continue;
                if (maxCount > 0 && clean.Count >= maxCount) break;
                clean.Add(w);
            }
            bool same = clean.Count == input.Count;
            for (int i = 0; same && i < clean.Count; i++)
                if (!string.Equals(clean[i], input[i], StringComparison.Ordinal)) same = false;
            if (same) return input;
            input.Clear();
            for (int i = 0; i < clean.Count; i++) input.Add(clean[i]);
            return input;
        }

        /// <summary>Deep copy of the substitution rules (Clone()/CopyFrom()).</summary>
        private static List<SubstitutionRule> CloneSubstitutionRules(List<SubstitutionRule> input)
        {
            List<SubstitutionRule> copy = new List<SubstitutionRule>();
            if (input == null) return copy;
            for (int i = 0; i < input.Count; i++)
                if (input[i] != null) copy.Add(input[i].Clone());
            return copy;
        }

        /// <summary>True when the two rule lists are structurally identical (used to keep the
        /// live list instance when normalization changes nothing).</summary>
        private static bool SameSubstitutionRules(List<SubstitutionRule> a, List<SubstitutionRule> b)
        {
            if (a == null || b == null || a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                SubstitutionRule x = a[i], y = b[i];
                if (x == null || y == null) return false;
                if (!string.Equals(x.Trigger, y.Trigger, StringComparison.Ordinal)) return false;
                if (!string.Equals(x.Replacement, y.Replacement, StringComparison.Ordinal)) return false;
                if (x.Enabled != y.Enabled) return false;
            }
            return true;
        }

        private static List<string> CleanProcessList(List<string> input)
        {
            List<string> clean = new List<string>();
            if (input == null) return clean;
            for (int i = 0; i < input.Count; i++)
            {
                string p = (input[i] ?? "").Trim();
                if (p.Length == 0) continue;
                bool dup = false;
                for (int j = 0; j < clean.Count; j++)
                    if (string.Equals(clean[j], p, StringComparison.OrdinalIgnoreCase)) dup = true;
                if (!dup) clean.Add(p);
            }
            return clean;
        }

        // ------------------------------------------------------------------
        public bool IsExcluded(string processName)
        {
            if (string.IsNullOrEmpty(processName)) return false;
            for (int i = 0; i < ExcludedProcesses.Count; i++)
            {
                if (string.Equals(ExcludedProcesses[i], processName, StringComparison.OrdinalIgnoreCase)) return true;
                if (string.Equals(ExcludedProcesses[i], processName + ".exe", StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        public void AddExclusion(string processName)
        {
            if (string.IsNullOrEmpty(processName)) return;
            if (!IsExcluded(processName))
            {
                ExcludedProcesses.Add(processName);
                Normalize();
            }
        }

        public void RemoveExclusion(string processName)
        {
            for (int i = ExcludedProcesses.Count - 1; i >= 0; i--)
                if (string.Equals(ExcludedProcesses[i], processName, StringComparison.OrdinalIgnoreCase))
                    ExcludedProcesses.RemoveAt(i);
        }

        public bool IsGameProcess(string processName)
        {
            return GameDetector.MatchesAny(processName, GameProcesses);
        }

        public void AddGameProcess(string processName)
        {
            if (string.IsNullOrEmpty(processName)) return;
            string p = processName.Trim();
            if (p.Length == 0 || IsGameProcess(p)) return;
            GameProcesses.Add(p);
            Normalize();
        }

        public void RemoveGameProcess(string processName)
        {
            for (int i = GameProcesses.Count - 1; i >= 0; i--)
                if (string.Equals(GameProcesses[i], (processName ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
                    GameProcesses.RemoveAt(i);
        }

        // ------------------------------------------------------------------
        //  v0.8: user word dictionary (userWords + learnedWords)
        // ------------------------------------------------------------------
        /// <summary>True when the text (or its word key) is a user or learned word; v0.11
        /// also matches by stem, so a learned form of an already listed word is not stored twice.</summary>
        public bool IsUserListed(string text)
        {
            return WordDictionary.ContainsStem(UserWords, text) || WordDictionary.ContainsStem(LearnedWords, text);
        }

        /// <summary>Remember the word the user typed before an auto-correction (lowercase word
        /// key). Returns false when the word is empty/already known, or the learned list is full;
        /// the learningEnabled switch is enforced by the pipeline.</summary>
        public bool LearnWord(string sourceText)
        {
            string key = WordDictionary.Key(sourceText);
            if (key.Length == 0 || key.Length > WordDictionary.MaxWordLength) return false;
            if (IsUserListed(key)) return false;
            if (LearnedWords.Count >= WordDictionary.MaxLearnedWords) return false;
            LearnedWords.Add(key);
            return true;
        }

        public void ClearLearnedWords()
        {
            LearnedWords.Clear();
        }

        // ------------------------------------------------------------------
        //  JSON
        // ------------------------------------------------------------------
        public Dictionary<string, object> ToJsonDict()
        {
            Dictionary<string, object> d = new Dictionary<string, object>(StringComparer.Ordinal);
            d["version"] = (long)Version;
            d["enabled"] = Enabled;
            d["mode"] = Mode;
            d["autoMinLetters"] = (long)AutoMinLetters;
            List<object> thr = new List<object>();
            for (int i = 0; i < Thresholds.Length; i++) thr.Add(Thresholds[i]);
            d["thresholds"] = thr;
            d["oovPenalty"] = OovPenalty;
            d["useWordDictionary"] = UseWordDictionary;
            d["hotkeysEnabled"] = HotkeysEnabled;
            d["hotkeyLastWord"] = HotkeyLastWord;
            d["hotkeySelection"] = HotkeySelection;
            d["hotkeyAddWord"] = HotkeyAddWord;
            d["allowHotkeysInMonitor"] = AllowHotkeysInMonitor;
            List<object> ex = new List<object>();
            for (int i = 0; i < ExcludedProcesses.Count; i++) ex.Add(ExcludedProcesses[i]);
            d["excludedProcesses"] = ex;
            d["autostart"] = Autostart;
            d["logDecisions"] = LogDecisions;
            d["redactText"] = RedactText;
            d["maxAutoRetypeLength"] = (long)MaxAutoRetypeLength;
            d["evaluateOnPunctuation"] = EvaluateOnPunctuation;
            d["silent"] = Silent;
            d["doubleShiftConvertEnabled"] = DoubleShiftConvertEnabled;
            d["doubleShiftWindowMs"] = (long)DoubleShiftWindowMs;
            d["segmentConvertTimeoutMs"] = (long)SegmentConvertTimeoutMs;
            d["pauseHookInGames"] = PauseHookInGames;
            d["pauseHookInGamesPollMs"] = (long)PauseHookInGamesPollMs;
            d["manualPaused"] = ManualPaused;
            d["gameAutoDetect"] = GameAutoDetect;
            d["gameFullscreenHeuristic"] = GameFullscreenHeuristic;
            List<object> games = new List<object>();
            for (int i = 0; i < GameProcesses.Count; i++) games.Add(GameProcesses[i]);
            d["gameProcesses"] = games;
            List<object> browsers = new List<object>();
            for (int i = 0; i < BrowserWhitelist.Count; i++) browsers.Add(BrowserWhitelist[i]);
            d["browserWhitelist"] = browsers;
            List<object> userWords = new List<object>();
            for (int i = 0; i < UserWords.Count; i++) userWords.Add(UserWords[i]);
            d["userWords"] = userWords;
            List<object> learnedWords = new List<object>();
            for (int i = 0; i < LearnedWords.Count; i++) learnedWords.Add(LearnedWords[i]);
            d["learnedWords"] = learnedWords;
            d["learningEnabled"] = LearningEnabled;
            d["fixStuckShift"] = FixStuckShift;
            d["hotkeyCycleCase"] = HotkeyCycleCase;
            d["substitutionsEnabled"] = SubstitutionsEnabled;
            d["substitutionMarker"] = SubstitutionMarker;
            List<object> substitutionRules = new List<object>();
            for (int i = 0; i < SubstitutionRules.Count; i++)
            {
                SubstitutionRule rule = SubstitutionRules[i];
                if (rule == null) continue;
                Dictionary<string, object> r = new Dictionary<string, object>(StringComparer.Ordinal);
                r["trigger"] = rule.Trigger == null ? "" : rule.Trigger;
                r["replacement"] = rule.Replacement == null ? "" : rule.Replacement;
                r["enabled"] = rule.Enabled;
                substitutionRules.Add(r);
            }
            d["substitutions"] = substitutionRules;
            d["uiaEnabled"] = UiaEnabled;
            d["uiaGating"] = UiaGating;
            d["uiaTimeoutMs"] = (long)UiaTimeoutMs;
            return d;
        }

        public static AppConfig FromJsonDict(Dictionary<string, object> d)
        {
            AppConfig c = new AppConfig();
            if (d == null) return c;
            c.Version = Json.GetInt(d, "version", c.Version);
            int loadedVersion = c.Version;
            c.Enabled = Json.GetBool(d, "enabled", c.Enabled);
            c.Mode = Json.GetString(d, "mode", c.Mode);
            c.AutoMinLetters = Json.GetInt(d, "autoMinLetters", c.AutoMinLetters);
            List<object> thr = Json.GetArray(d, "thresholds");
            if (thr != null && thr.Count > 0)
            {
                c.Thresholds = new double[6];
                for (int i = 0; i < 6; i++)
                {
                    if (i < thr.Count)
                    {
                        object v = thr[i];
                        if (v is double) c.Thresholds[i] = (double)v;
                        else if (v is long) c.Thresholds[i] = (long)v;
                        else c.Thresholds[i] = 0;
                    }
                    else c.Thresholds[i] = 0;
                }
            }
            c.OovPenalty = Json.GetDouble(d, "oovPenalty", c.OovPenalty);
            c.UseWordDictionary = Json.GetBool(d, "useWordDictionary", c.UseWordDictionary);
            c.HotkeysEnabled = Json.GetBool(d, "hotkeysEnabled", c.HotkeysEnabled);
            c.HotkeyLastWord = Json.GetString(d, "hotkeyLastWord", c.HotkeyLastWord);
            c.HotkeySelection = Json.GetString(d, "hotkeySelection", c.HotkeySelection);
            c.HotkeyAddWord = Json.GetString(d, "hotkeyAddWord", c.HotkeyAddWord);
            c.AllowHotkeysInMonitor = Json.GetBool(d, "allowHotkeysInMonitor", c.AllowHotkeysInMonitor);
            List<object> ex = Json.GetArray(d, "excludedProcesses");
            if (ex != null)
            {
                c.ExcludedProcesses = new List<string>();
                for (int i = 0; i < ex.Count; i++)
                    if (ex[i] is string) c.ExcludedProcesses.Add((string)ex[i]);
            }
            c.Autostart = Json.GetBool(d, "autostart", c.Autostart);
            c.LogDecisions = Json.GetBool(d, "logDecisions", c.LogDecisions);
            // v11 key (v0.15): missing in v10 and older -> default true (redacted log)
            c.RedactText = Json.GetBool(d, "redactText", c.RedactText);
            c.MaxAutoRetypeLength = Json.GetInt(d, "maxAutoRetypeLength", c.MaxAutoRetypeLength);
            c.EvaluateOnPunctuation = Json.GetBool(d, "evaluateOnPunctuation", c.EvaluateOnPunctuation);
            c.Silent = Json.GetBool(d, "silent", c.Silent);
            c.PauseHookInGames = Json.GetBool(d, "pauseHookInGames", c.PauseHookInGames);
            c.PauseHookInGamesPollMs = Json.GetInt(d, "pauseHookInGamesPollMs", c.PauseHookInGamesPollMs);
            c.ManualPaused = Json.GetBool(d, "manualPaused", c.ManualPaused);
            c.GameAutoDetect = Json.GetBool(d, "gameAutoDetect", c.GameAutoDetect);
            c.GameFullscreenHeuristic = Json.GetBool(d, "gameFullscreenHeuristic", c.GameFullscreenHeuristic);
            List<object> games = Json.GetArray(d, "gameProcesses");
            if (games != null)
            {
                c.GameProcesses = new List<string>();
                for (int i = 0; i < games.Count; i++)
                    if (games[i] is string) c.GameProcesses.Add((string)games[i]);
            }
            List<object> browsers = Json.GetArray(d, "browserWhitelist");
            if (browsers != null)
            {
                c.BrowserWhitelist = new List<string>();
                for (int i = 0; i < browsers.Count; i++)
                    if (browsers[i] is string) c.BrowserWhitelist.Add((string)browsers[i]);
            }

            // v6 keys (v0.8): user word dictionary
            List<object> userWords = Json.GetArray(d, "userWords");
            if (userWords != null)
            {
                c.UserWords = new List<string>();
                for (int i = 0; i < userWords.Count; i++)
                    if (userWords[i] is string) c.UserWords.Add((string)userWords[i]);
            }
            List<object> learnedWords = Json.GetArray(d, "learnedWords");
            if (learnedWords != null)
            {
                c.LearnedWords = new List<string>();
                for (int i = 0; i < learnedWords.Count; i++)
                    if (learnedWords[i] is string) c.LearnedWords.Add((string)learnedWords[i]);
            }
            c.LearningEnabled = Json.GetBool(d, "learningEnabled", c.LearningEnabled);

            // v9 keys (v0.11): stuck-Shift normalization and the add-word hotkey. Missing
            // keys (v8 and older) keep the safe defaults.
            c.FixStuckShift = Json.GetBool(d, "fixStuckShift", c.FixStuckShift);

            // v10 keys (v0.12): case-cycle hotkey and substitution templates. Missing keys
            // (v9 and older) keep the safe defaults.
            c.HotkeyCycleCase = Json.GetString(d, "hotkeyCycleCase", c.HotkeyCycleCase);
            c.SubstitutionsEnabled = Json.GetBool(d, "substitutionsEnabled", c.SubstitutionsEnabled);
            c.SubstitutionMarker = Json.GetString(d, "substitutionMarker", c.SubstitutionMarker);
            List<object> substitutionRules = Json.GetArray(d, "substitutions");
            if (substitutionRules != null)
            {
                c.SubstitutionRules = new List<SubstitutionRule>();
                for (int i = 0; i < substitutionRules.Count; i++)
                {
                    Dictionary<string, object> r = Json.AsObject(substitutionRules[i]);
                    if (r == null) continue;
                    SubstitutionRule rule = new SubstitutionRule();
                    rule.Trigger = Json.GetString(r, "trigger", "");
                    rule.Replacement = Json.GetString(r, "replacement", "");
                    rule.Enabled = Json.GetBool(r, "enabled", true);
                    c.SubstitutionRules.Add(rule);
                }
            }

            // v7 keys (v0.9): UI Automation context gating. Missing keys (v6 and older)
            // keep the defaults: probe enabled, password-only gating, 80 ms timeout.
            c.UiaEnabled = Json.GetBool(d, "uiaEnabled", c.UiaEnabled);
            c.UiaGating = Json.GetString(d, "uiaGating", c.UiaGating);
            c.UiaTimeoutMs = Json.GetInt(d, "uiaTimeoutMs", c.UiaTimeoutMs);

            // v3 keys
            c.DoubleShiftConvertEnabled = Json.GetBool(d, "doubleShiftConvertEnabled", c.DoubleShiftConvertEnabled);
            c.DoubleShiftWindowMs = Json.GetInt(d, "doubleShiftWindowMs", c.DoubleShiftWindowMs);
            c.SegmentConvertTimeoutMs = Json.GetInt(d, "segmentConvertTimeoutMs", c.SegmentConvertTimeoutMs);

            // v2 -> v3 migration: old undo* keys are understood but never written again
            if (loadedVersion < 3)
            {
                if (d.ContainsKey("undoEnabled"))
                    c.DoubleShiftConvertEnabled = Json.GetBool(d, "undoEnabled", c.DoubleShiftConvertEnabled);
                if (d.ContainsKey("undoDoubleShiftWindowMs"))
                    c.DoubleShiftWindowMs = Json.GetInt(d, "undoDoubleShiftWindowMs", c.DoubleShiftWindowMs);
                if (d.ContainsKey("undoTimeoutMs"))
                    c.SegmentConvertTimeoutMs = Json.GetInt(d, "undoTimeoutMs", c.SegmentConvertTimeoutMs);
            }

            // v3 -> v4 migration: only the old DEFAULT hotkeys are replaced; custom
            // bindings are preserved (F-row is missing on many laptops).
            if (loadedVersion < 4)
            {
                if (string.Equals(c.HotkeyLastWord, "Ctrl+Shift+F11", StringComparison.OrdinalIgnoreCase))
                    c.HotkeyLastWord = "Ctrl+Shift+1";
                if (string.Equals(c.HotkeySelection, "Ctrl+Shift+F12", StringComparison.OrdinalIgnoreCase))
                    c.HotkeySelection = "Ctrl+Shift+2";
            }

            // v7 -> v8 migration: single letters became convertible (dictionary-gated).
            // Only the old default (2) is raised to 1; an explicit user value is kept.
            if (loadedVersion < 8 && c.AutoMinLetters == 2) c.AutoMinLetters = 1;

            // v8 -> v9 migration: only the two new keys are added with their defaults
            // (fixStuckShift=true, hotkeyAddWord="Ctrl+Shift+3"); every v8 setting is kept.
            // The defaults are already in place unless the JSON carried the keys.
            //
            // v9 -> v10 migration: only the v0.12 keys are added with their defaults
            // (hotkeyCycleCase="Ctrl+Shift+4", substitutionsEnabled=true, empty substitutions,
            // substitutionMarker="|"); every v9 setting is kept. Nothing to rewrite explicitly:
            // the defaults are already in place unless the JSON carried the keys.

            bool wasOld = loadedVersion < SchemaVersion;
            c.Version = SchemaVersion;
            c.WasMigrated = wasOld;
            c.Normalize();
            return c;
        }

        /// <summary>Load config; returns defaults when the file is missing. Throws on malformed JSON.</summary>
        public static AppConfig Load(string path)
        {
            if (!File.Exists(path)) return new AppConfig();
            string text = File.ReadAllText(path, Encoding.UTF8);
            object parsed = Json.Parse(text);
            Dictionary<string, object> d = Json.AsObject(parsed);
            if (d == null) throw new FormatException("config root is not a JSON object");
            return FromJsonDict(d);
        }

        public void Save(string path)
        {
            Normalize();
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string text = Json.SerializePretty(ToJsonDict());
            File.WriteAllText(path, text + "\r\n", new UTF8Encoding(false));
        }

        // ------------------------------------------------------------------
        //  autostart (HKCU\Software\Microsoft\Windows\CurrentVersion\Run)
        // ------------------------------------------------------------------
        public const string RunKeyPath = "Software\\Microsoft\\Windows\\CurrentVersion\\Run";
        public const string RunValueName = "KeyFlowPrototype";

        public static string AutostartCommand()
        {
            string exe = Path.Combine(AppDir, "KeyFlow.exe");
            return "\"" + exe + "\" --silent";
        }

        public static bool IsAutostartEnabled()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    if (k == null) return false;
                    return k.GetValue(RunValueName) != null;
                }
            }
            catch { return false; }
        }

        public static bool SetAutostart(bool enabled)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKeyPath))
                {
                    if (k == null) return false;
                    if (enabled) k.SetValue(RunValueName, AutostartCommand(), RegistryValueKind.String);
                    else k.DeleteValue(RunValueName, false);
                }
                return true;
            }
            catch { return false; }
        }
    }
}