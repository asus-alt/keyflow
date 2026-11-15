// SelfTest.cs -- --selftest, --tune and --decide CLI modes.
// --selftest never installs a hook, never sends input, never touches the clipboard,
// never writes to the real %APPDATA% config (it uses a temp file) and exits 0/1.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace KeyFlow
{
    internal sealed class CorpusRow
    {
        public string Id;
        public string Category;
        public string Layout;
        public string Typed;
        public string Label;
        public string Expected;
        public string Note;
        public bool WantConvert { get { return Label == "convert"; } }
    }

    internal sealed class EvalResult
    {
        public int Total;
        public int TP;
        public int FP;
        public int FN;
        public int TN;
        public int TextMismatches;
        public double Accuracy;
        public double Precision;
        public double Recall;
        public double F1;
        public List<string> Failures = new List<string>();
        public Dictionary<string, int[]> ByCategory = new Dictionary<string, int[]>(StringComparer.Ordinal);
    }

    /// <summary>Test double for ITextCorrector: records the intended correction, sends nothing.</summary>
    internal sealed class RecordingCorrector : ITextCorrector
    {
        public readonly List<string> Retypes = new List<string>();
        public readonly List<string> Plans = new List<string>();
        public readonly List<string> LayoutSwitches = new List<string>();
        public string LastSelectionError;

        public void Retype(int backspaces, string text, string targetLayout)
        {
            Retypes.Add(backspaces + "|" + text + "|" + targetLayout);
            Plans.Add("backspace(" + backspaces + ") -> layout(" + targetLayout + ") -> unicode(\"" + text + "\")");
        }

        public string ConvertSelection(string sourceLayout, out string error)
        {
            error = "selection conversion is not exercised in --selftest";
            LastSelectionError = error;
            return null;
        }

        public void SwitchLayout(string layout)
        {
            LayoutSwitches.Add(layout);
        }
    }

    /// <summary>Test double for the window probe: describes only the windows registered here.</summary>
    internal sealed class FakeWindowProbe : IWindowProbe
    {
        private readonly Dictionary<IntPtr, WindowInfo> _windows = new Dictionary<IntPtr, WindowInfo>();

        public void SetFullscreen(IntPtr hwnd, int width, int height, bool hasCaption)
        {
            SetWindow(hwnd, 0, 0, width, height, width, height, hasCaption, true);
        }

        public void SetWindow(IntPtr hwnd, int x, int y, int width, int height,
                              int monitorWidth, int monitorHeight, bool hasCaption, bool visible)
        {
            WindowInfo wi = new WindowInfo();
            wi.Hwnd = hwnd;
            wi.Left = x;
            wi.Top = y;
            wi.Right = x + width;
            wi.Bottom = y + height;
            wi.MonitorLeft = 0;
            wi.MonitorTop = 0;
            wi.MonitorRight = monitorWidth;
            wi.MonitorBottom = monitorHeight;
            wi.HasCaption = hasCaption;
            wi.Visible = visible;
            _windows[hwnd] = wi;
        }

        public WindowInfo Describe(IntPtr hwnd)
        {
            WindowInfo wi;
            if (_windows.TryGetValue(hwnd, out wi)) return wi;
            return null;
        }
    }

    /// <summary>Test double for IKeyboardHook: counts Install/Uninstall, never touches Win32.</summary>
    internal sealed class FakeKeyboardHook : IKeyboardHook
    {
        public int InstallCount;
        public int UninstallCount;
        private bool _installed;

        public bool Install()
        {
            InstallCount++;
            _installed = true;
            return true;
        }

        public void Uninstall()
        {
            UninstallCount++;
            _installed = false;
        }

        public bool Installed { get { return _installed; } }
        public IntPtr Handle { get { return IntPtr.Zero; } }
    }

    internal static class SelfTest
    {
        private static int _checks;
        private static int _failures;
        private static readonly List<string> _groupNames = new List<string>();
        private static readonly List<int> _groupStarts = new List<int>();

        private static void Mark(string name)
        {
            _groupNames.Add(name);
            _groupStarts.Add(_checks);
        }

        private static void PrintGroups()
        {
            Console.WriteLine("checks per group:");
            for (int i = 0; i < _groupNames.Count; i++)
            {
                int next = (i + 1 < _groupStarts.Count) ? _groupStarts[i + 1] : _checks;
                Console.WriteLine("  " + _groupNames[i].PadRight(30) + (next - _groupStarts[i]).ToString().PadLeft(4) + " checks");
            }
        }

        // ------------------------------------------------------------------
        public static int Run(string modelPath, string testDataDir)
        {
            Console.WriteLine("KeyFlow selftest");
            Console.WriteLine("================");
            _checks = 0;
            _failures = 0;
            _groupNames.Clear();
            _groupStarts.Clear();

            ModelSet models;
            try
            {
                models = ModelSet.Load(modelPath);
            }
            catch (Exception ex)
            {
                Console.WriteLine("FATAL: cannot load language model: " + ex.Message);
                return 1;
            }

            Console.WriteLine("[model] path=" + models.Path);
            Console.WriteLine("        size=" + (models.FileBytes / 1024) + " KB"
                + "  en_words=" + models.En.WordLog10.Count + "  ru_words=" + models.Ru.WordLog10.Count
                + "  en_trigrams=" + NonZero(models.En.Tri) + "  ru_trigrams=" + NonZero(models.Ru.Tri));
            Check(models.En.Alphabet.Length == 28, "en alphabet has 28 symbols (26 letters + 2 boundaries)", "got " + models.En.Alphabet.Length);
            Check(models.Ru.Alphabet.Length == 35, "ru alphabet has 35 symbols (33 letters + 2 boundaries)", "got " + models.Ru.Alphabet.Length);
            Check(models.En.WordLog10.Count > 1000, "en dictionary loaded", "entries=" + models.En.WordLog10.Count);
            Check(models.Ru.WordLog10.Count > 1000, "ru dictionary loaded", "entries=" + models.Ru.WordLog10.Count);

            // ---- [1/12] layout conversion fixtures ----
            Console.WriteLine();
            Console.WriteLine("[1/12] layout conversion (EN <-> RU <-> UK)");
            Mark("layout conversion");
            string pairsPath = Path.Combine(testDataDir, "layout_pairs.tsv");
            int pairCount = 0;
            if (!File.Exists(pairsPath))
            {
                Check(false, "testdata/layout_pairs.tsv exists", pairsPath);
            }
            else
            {
                string[] lines = File.ReadAllLines(pairsPath, Encoding.UTF8);
                for (int i = 1; i < lines.Length; i++)
                {
                    string line = lines[i];
                    if (line == null || line.Trim().Length == 0) continue;
                    string[] f = line.Split('\t');
                    if (f.Length < 2) continue;
                    string en = f[0];
                    string ru = f[1];
                    pairCount++;
                    string gotRu = LayoutMap.Convert(en, LayoutMap.En, LayoutMap.Ru);
                    Check(gotRu == ru, "en->ru " + Show(en), "expected " + Show(ru) + " got " + Show(gotRu));
                    string gotEn = LayoutMap.Convert(ru, LayoutMap.Ru, LayoutMap.En);
                    Check(gotEn == en, "ru->en " + Show(ru), "expected " + Show(en) + " got " + Show(gotEn));
                    Check(LayoutMap.Convert(ru, LayoutMap.Ru, LayoutMap.Ru) == ru, "identity conversion", "");
                }
                Console.WriteLine("  " + pairCount + " fixtures checked in both directions (" + (pairCount * 2) + " conversions)");
            }
            CheckEq(LayoutMap.Convert("ghbdtn", "en", "uk"), "\u043f\u0440\u0438\u0432\u0435\u0442", "uk: ghbdtn -> \u043f\u0440\u0438\u0432\u0435\u0442");
            CheckEq(LayoutMap.Convert("s", "en", "uk"), "\u0456", "uk: s -> \u0456");
            CheckEq(LayoutMap.Convert("]", "en", "uk"), "\u0457", "uk: ] -> \u0457");
            CheckEq(LayoutMap.Convert("\u0060", "en", "uk"), "\u0491", "uk: grave -> \u0491");
            CheckEq(LayoutMap.Convert("'", "en", "uk"), "\u0454", "uk: ' -> \u0454");
            CheckEq(LayoutMap.Convert("\u044b", "ru", "uk"), "\u0456", "ru \u044b -> uk \u0456");
            CheckEq(LayoutMap.Convert("Ghbdtn", "en", "ru"), "\u041f\u0440\u0438\u0432\u0435\u0442", "case preserved EN->RU");
            CheckEq(LayoutMap.Convert("\u041f\u0440\u0438\u0432\u0435\u0442", "ru", "en"), "Ghbdtn", "case preserved RU->EN");
            CheckEq(LayoutMap.Convert("ghbdtn? vbh", "en", "ru"), "\u043f\u0440\u0438\u0432\u0435\u0442, \u043c\u0438\u0440", "punctuation via shift+/");

            // ---- [2/12] virtual-key translation ----
            Console.WriteLine();
            Console.WriteLine("[2/12] virtual-key -> character translation");
            Mark("VK to character");
            char ch;
            ch = LayoutMap.CharForVk(0x51, false, false, "en"); Check(ch == 'q', "Q key EN", "got " + Show(ch));
            ch = LayoutMap.CharForVk(0x51, true, false, "en"); Check(ch == 'Q', "Shift+Q EN", "got " + Show(ch));
            ch = LayoutMap.CharForVk(0x51, false, false, "ru"); Check(ch == '\u0439', "Q key RU", "got " + Show(ch));
            ch = LayoutMap.CharForVk(0x51, false, true, "ru"); Check(ch == '\u0419', "CapsLock Q RU", "got " + Show(ch));
            ch = LayoutMap.CharForVk(0x31, true, false, "en"); Check(ch == '!', "Shift+1 EN", "got " + Show(ch));
            ch = LayoutMap.CharForVk(0x31, true, false, "ru"); Check(ch == '!', "Shift+1 RU (identity)", "got " + Show(ch));
            ch = LayoutMap.CharForVk(0xBF, true, false, "en"); Check(ch == '?', "Shift+/ EN", "got " + Show(ch));
            ch = LayoutMap.CharForVk(0xBF, true, false, "ru"); Check(ch == ',', "Shift+/ RU", "got " + Show(ch));
            ch = LayoutMap.CharForVk(0xBF, false, false, "ru"); Check(ch == '.', "/ RU", "got " + Show(ch));
            ch = LayoutMap.CharForVk(0xBA, false, false, "ru"); Check(ch == '\u0436', "; RU", "got " + Show(ch));
            ch = LayoutMap.CharForVk(0xBA, true, false, "ru"); Check(ch == '\u0416', "Shift+; RU", "got " + Show(ch));
            ch = LayoutMap.CharForVk(0x4E, false, false, "ru"); Check(ch == '\u0442', "N key RU", "got " + Show(ch));
            ch = LayoutMap.CharForVk(0x70, false, false, "ru"); Check(ch == '\u0000', "F1 is not a character", "got " + (int)ch);

            // ---- [3/12] detector on the labeled corpus ----
            Console.WriteLine();
            Console.WriteLine("[3/12] detector on labeled corpus (held-out word forms)");
            Mark("detector on corpus");
            AppConfig defaults = new AppConfig();
            DetectorOptions options = DetectorOptions.FromConfig(defaults);
            Detector detector = new Detector(models, options);
            string selftestCorpus = Path.Combine(testDataDir, "corpus_selftest.tsv");
            EvalResult testResult = null;
            List<CorpusRow> testRows = null;
            if (!File.Exists(selftestCorpus))
            {
                Check(false, "testdata/corpus_selftest.tsv exists", selftestCorpus);
            }
            else
            {
                testRows = LoadCorpus(selftestCorpus);
                Check(testRows.Count >= 200, "corpus has >= 200 cases", "got " + testRows.Count);
                testResult = Evaluate(detector, testRows, options.AutoMinLetters, true, 25);
                PrintEval("selftest corpus", testResult, testRows.Count);
                Check(testResult.Accuracy >= 0.93, "detector accuracy >= 0.93", "got " + Pct(testResult.Accuracy));
                Check(testResult.Precision >= 0.93, "detector precision >= 0.93", "got " + Pct(testResult.Precision));
                int oov = CountOov(testRows, models);
                Console.WriteLine("  dictionary coverage: " + (testRows.Count - oov) + "/" + testRows.Count
                    + " cases have all intended words in the 30k word dictionary ("
                    + oov + " cases exercise character-n-gram fallback)");
                if (testResult.Failures.Count > 0)
                {
                    Console.WriteLine("  failures: " + testResult.Failures.Count + " of " + testRows.Count + " cases"
                        + " (fp=" + testResult.FP + ", fn=" + testResult.FN + ", wrong-target-text decisions=" + testResult.TextMismatches + "):");
                    for (int i = 0; i < testResult.Failures.Count; i++) Console.WriteLine("    " + testResult.Failures[i]);
                }
                else Console.WriteLine("  failures: none");
            }

            // ---- [4/12] dev corpus sanity ----
            Console.WriteLine();
            Console.WriteLine("[4/12] dev corpus (used for threshold tuning; informational)");
            Mark("dev corpus");
            string devCorpus = Path.Combine(testDataDir, "corpus_dev.tsv");
            if (File.Exists(devCorpus))
            {
                List<CorpusRow> devRows = LoadCorpus(devCorpus);
                EvalResult devResult = Evaluate(detector, devRows, options.AutoMinLetters, false, 0);
                PrintEval("dev corpus", devResult, devRows.Count);
            }
            else Check(false, "testdata/corpus_dev.tsv exists", devCorpus);

            // ---- [5/12] config save/load roundtrip ----
            Console.WriteLine();
            Console.WriteLine("[5/12] config save/load roundtrip");
            Mark("config roundtrip");
            string tempDir = Path.Combine(Path.GetTempPath(), "keyflow-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                AppConfig c = new AppConfig();
                c.Enabled = false;
                c.Mode = AppConfig.ModeActive;
                c.AutoMinLetters = 3;
                c.Thresholds = new double[] { 0.05, 1.5, 2.5, 3.5, 0.5, -0.5 };
                c.OovPenalty = -2.25;
                c.UseWordDictionary = false;
                c.HotkeysEnabled = false;
                c.HotkeyLastWord = "Alt+Shift+K";
                c.HotkeySelection = "Ctrl+Alt+F9";
                c.AllowHotkeysInMonitor = true;
                c.ExcludedProcesses.Add("notepad.exe");
                c.ExcludedProcesses.Add("cmd.exe");
                c.Autostart = true;
                c.LogDecisions = false;
                c.MaxAutoRetypeLength = 33;
                c.EvaluateOnPunctuation = false;
                c.Silent = true;
                c.DoubleShiftConvertEnabled = false;
                c.DoubleShiftWindowMs = 350;
                c.SegmentConvertTimeoutMs = 120000;
                c.GameAutoDetect = false;
                c.GameFullscreenHeuristic = false;
                c.GameProcesses.Add("mygame.exe");
                c.BrowserWhitelist.Add("mybrowser");
                c.PauseHookInGames = false;
                c.PauseHookInGamesPollMs = 700;
                c.ManualPaused = true;
                c.UserWords.Add("Kuen");
                c.UserWords.Add("ghbdtn");
                c.LearnedWords.Add("\u043f\u0440\u0438\u0432\u0435\u0442");
                c.LearningEnabled = false;
                string cfgPath = Path.Combine(tempDir, "config.json");
                c.Save(cfgPath);
                AppConfig l = AppConfig.Load(cfgPath);
                Check(l.Enabled == c.Enabled, "config.enabled roundtrip", "");
                Check(l.Mode == c.Mode, "config.mode roundtrip", "");
                Check(l.AutoMinLetters == c.AutoMinLetters, "config.autoMinLetters roundtrip", "");
                Check(l.OovPenalty == c.OovPenalty, "config.oovPenalty roundtrip", "");
                Check(l.UseWordDictionary == c.UseWordDictionary, "config.useWordDictionary roundtrip", "");
                Check(l.HotkeysEnabled == c.HotkeysEnabled, "config.hotkeysEnabled roundtrip", "");
                Check(l.HotkeyLastWord == c.HotkeyLastWord && l.HotkeySelection == c.HotkeySelection, "config.hotkeys roundtrip", "");
                Check(l.AllowHotkeysInMonitor == c.AllowHotkeysInMonitor, "config.allowHotkeysInMonitor roundtrip", "");
                Check(l.ExcludedProcesses.Count == 2 && l.ExcludedProcesses[0] == "notepad.exe", "config.exclusions roundtrip", "");
                Check(l.Autostart == c.Autostart, "config.autostart roundtrip", "");
                Check(l.LogDecisions == c.LogDecisions, "config.logDecisions roundtrip", "");
                Check(l.MaxAutoRetypeLength == c.MaxAutoRetypeLength, "config.maxAutoRetypeLength roundtrip", "");
                Check(l.EvaluateOnPunctuation == c.EvaluateOnPunctuation, "config.evaluateOnPunctuation roundtrip", "");
                Check(l.Silent == c.Silent, "config.silent roundtrip", "");
                bool thresholdsOk = l.Thresholds.Length == 6;
                for (int i = 0; thresholdsOk && i < 6; i++) if (Math.Abs(l.Thresholds[i] - c.Thresholds[i]) > 1e-9) thresholdsOk = false;
                Check(thresholdsOk, "config.thresholds roundtrip", "");
                Check(l.DoubleShiftConvertEnabled == c.DoubleShiftConvertEnabled, "config.doubleShiftConvertEnabled roundtrip", "");
                Check(l.DoubleShiftWindowMs == c.DoubleShiftWindowMs, "config.doubleShiftWindowMs roundtrip", "");
                Check(l.SegmentConvertTimeoutMs == c.SegmentConvertTimeoutMs, "config.segmentConvertTimeoutMs roundtrip", "");
                Check(l.GameAutoDetect == c.GameAutoDetect, "config.gameAutoDetect roundtrip", "");
                Check(l.GameFullscreenHeuristic == c.GameFullscreenHeuristic, "config.gameFullscreenHeuristic roundtrip", "");
                Check(l.GameProcesses.Count == 1 && l.GameProcesses[0] == "mygame.exe", "config.gameProcesses roundtrip", "");
                Check(l.PauseHookInGames == c.PauseHookInGames && l.PauseHookInGamesPollMs == c.PauseHookInGamesPollMs
                      && l.ManualPaused == c.ManualPaused,
                      "config hook-pause keys roundtrip", "pauseHookInGames=" + l.PauseHookInGames
                      + " poll=" + l.PauseHookInGamesPollMs + " manualPaused=" + l.ManualPaused);
                bool browserOk = false;
                for (int i = 0; i < l.BrowserWhitelist.Count; i++)
                    if (l.BrowserWhitelist[i] == "mybrowser") browserOk = true;
                Check(browserOk, "config.browserWhitelist roundtrip", "");
                Check(l.UserWords.Count == 2 && l.UserWords[0] == "kuen" && l.UserWords[1] == "ghbdtn",
                      "config.userWords roundtrip (normalized lowercase)", "count=" + l.UserWords.Count);
                Check(l.LearnedWords.Count == 1 && l.LearnedWords[0] == "\u043f\u0440\u0438\u0432\u0435\u0442",
                      "config.learnedWords roundtrip", "count=" + l.LearnedWords.Count);
                Check(!l.LearningEnabled, "config.learningEnabled roundtrip", "");

                AppConfig badToggle = new AppConfig();
                badToggle.DoubleShiftWindowMs = 1;
                badToggle.SegmentConvertTimeoutMs = 1;
                badToggle.PauseHookInGamesPollMs = 1;
                badToggle.Normalize();
                Check(badToggle.DoubleShiftWindowMs == 100 && badToggle.SegmentConvertTimeoutMs == 1000
                      && badToggle.PauseHookInGamesPollMs == 100,
                      "config timing clamps (toggle + game poll)", "");

                // v2 -> v4 migration on load (undo* -> toggle keys, old default hotkeys -> new)
                string v2Path = Path.Combine(tempDir, "config-v2.json");
                File.WriteAllText(v2Path,
                    "{\"version\":2,\"enabled\":true,\"mode\":\"active\",\"undoEnabled\":false,"
                    + "\"undoDoubleShiftWindowMs\":350,\"undoTimeoutMs\":120000}",
                    new UTF8Encoding(false));
                AppConfig migrated = AppConfig.Load(v2Path);
                Check(migrated.Version == AppConfig.SchemaVersion, "config v2 migration bumps the schema version", "version=" + migrated.Version);
                Check(migrated.WasMigrated, "config v2 migration is flagged for re-saving", "");
                Check(!migrated.DoubleShiftConvertEnabled && migrated.DoubleShiftWindowMs == 350
                      && migrated.SegmentConvertTimeoutMs == 120000,
                      "config v2 migration maps undo* keys", "enabled=" + migrated.DoubleShiftConvertEnabled
                      + " window=" + migrated.DoubleShiftWindowMs + " timeout=" + migrated.SegmentConvertTimeoutMs);
                Check(migrated.PauseHookInGames && migrated.GameAutoDetect && !migrated.ManualPaused,
                      "config migration defaults pauseHookInGames=true, manualPaused=false", "");
                Check(migrated.HotkeyLastWord == "Ctrl+Shift+1" && migrated.HotkeySelection == "Ctrl+Shift+2",
                      "config migration installs the new default hotkeys",
                      migrated.HotkeyLastWord + " / " + migrated.HotkeySelection);
                string v4Path = Path.Combine(tempDir, "config-v4.json");
                migrated.Save(v4Path);
                string v4Text = File.ReadAllText(v4Path, Encoding.UTF8);
                Check(v4Text.Contains("doubleShiftWindowMs") && v4Text.Contains("segmentConvertTimeoutMs")
                      && !v4Text.Contains("undoDoubleShiftWindowMs"),
                      "config migration writes only the new keys", "");
                AppConfig reloadedV4 = AppConfig.Load(v4Path);
                Check(!reloadedV4.WasMigrated && reloadedV4.DoubleShiftWindowMs == 350,
                      "config v4 reload does not migrate again", "");

                // v3 -> v4: ONLY the old default hotkeys are replaced
                string v3OldHotkeys = Path.Combine(tempDir, "config-v3-oldhotkeys.json");
                File.WriteAllText(v3OldHotkeys,
                    "{\"version\":3,\"enabled\":true,\"mode\":\"monitor\","
                    + "\"hotkeyLastWord\":\"Ctrl+Shift+F11\",\"hotkeySelection\":\"Ctrl+Shift+F12\"}",
                    new UTF8Encoding(false));
                AppConfig migratedHotkeys = AppConfig.Load(v3OldHotkeys);
                Check(migratedHotkeys.Version == AppConfig.SchemaVersion && migratedHotkeys.WasMigrated,
                      "config v3 migration bumps the schema version", "version=" + migratedHotkeys.Version);
                Check(migratedHotkeys.HotkeyLastWord == "Ctrl+Shift+1" && migratedHotkeys.HotkeySelection == "Ctrl+Shift+2",
                      "config v3->v4 migration replaces the old default hotkeys",
                      migratedHotkeys.HotkeyLastWord + " / " + migratedHotkeys.HotkeySelection);
                string v3CustomHotkeys = Path.Combine(tempDir, "config-v3-customhotkeys.json");
                File.WriteAllText(v3CustomHotkeys,
                    "{\"version\":3,\"enabled\":true,\"mode\":\"monitor\","
                    + "\"hotkeyLastWord\":\"Alt+Shift+K\",\"hotkeySelection\":\"Ctrl+Alt+F9\"}",
                    new UTF8Encoding(false));
                AppConfig customHotkeys = AppConfig.Load(v3CustomHotkeys);
                Check(customHotkeys.HotkeyLastWord == "Alt+Shift+K" && customHotkeys.HotkeySelection == "Ctrl+Alt+F9",
                      "config migration keeps custom hotkeys",
                      customHotkeys.HotkeyLastWord + " / " + customHotkeys.HotkeySelection);

                AppConfig defaultsCfg = new AppConfig();
                uint defMods, defVk;
                Check(defaultsCfg.HotkeyLastWord == "Ctrl+Shift+1" && defaultsCfg.HotkeySelection == "Ctrl+Shift+2",
                      "default hotkeys are Ctrl+Shift+1 / Ctrl+Shift+2", "");
                Check(defaultsCfg.UserWords.Count == 0 && defaultsCfg.LearnedWords.Count == 0
                      && defaultsCfg.LearningEnabled,
                      "defaults: empty dictionaries and learningEnabled=true", "");
                Check(HotkeyWindow.ParseHotkey(defaultsCfg.HotkeyLastWord, out defMods, out defVk),
                      "default toggle hotkey parses", defaultsCfg.HotkeyLastWord);
                Check(HotkeyWindow.ParseHotkey(defaultsCfg.HotkeySelection, out defMods, out defVk),
                      "default selection hotkey parses", defaultsCfg.HotkeySelection);

                AppConfig missing = AppConfig.Load(Path.Combine(tempDir, "absent.json"));
                Check(missing.Mode == AppConfig.ModeMonitor && missing.Enabled, "missing config file -> defaults", "");

                AppConfig bad = new AppConfig();
                bad.Mode = "weird";
                bad.AutoMinLetters = 99;
                bad.OovPenalty = 5;
                bad.Thresholds = new double[] { 999, -999, 0, 0, 0, 0 };
                bad.Normalize();
                Check(bad.Mode == AppConfig.ModeMonitor && bad.AutoMinLetters == 6 && bad.OovPenalty == 0.0
                      && bad.Thresholds[0] == 10.0 && bad.Thresholds[1] == -5.0, "config normalization clamps", "");

                // settings dialog smoke test: construct + dispose without showing it
                try
                {
                    AppConfig dlgCfg = new AppConfig();
                    dlgCfg.ExcludedProcesses.Add("notepad.exe");
                    dlgCfg.UserWords.Add("kuen");
                    dlgCfg.LearnedWords.Add("ghbdtn");
                    using (SettingsForm form = new SettingsForm(dlgCfg, models))
                    {
                        Check(form.Text.Length > 0 && form.Result != null && form.Result.ExcludedProcesses.Count == 1,
                            "settings dialog constructs and exposes a config copy", "");
                        bool titleOk = false;
                        for (int ci = 0; ci < form.Controls.Count; ci++)
                        {
                            Label lbl = form.Controls[ci] as Label;
                            if (lbl != null && lbl.Text != null && lbl.Text.Contains("0.8")) titleOk = true;
                        }
                        Check(form.Result.UserWords.Count == 1 && form.Result.LearnedWords.Count == 1 && titleOk,
                              "settings dialog exposes userWords/learnedWords and the 0.8 title", form.Text);
                    }
                }
                catch (Exception ex)
                {
                    Check(false, "settings dialog constructs", ex.GetType().Name + ": " + ex.Message);
                }
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }

            // ---- [6/12] user dictionary, learning and short words (v0.8) ----
            Console.WriteLine();
            Console.WriteLine("[6/12] user dictionary, learning and short words (v0.8, simulated events)");
            Mark("user dictionary + learning");
            IntPtr fakeHwnd = (IntPtr)0x00012345; // shared with the simulated-event sections below
            string dictTempDir = Path.Combine(Path.GetTempPath(), "keyflow-dict-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(dictTempDir);

                // (a) userWords: a listed word is never auto-converted
                Check(new Detector(models, new DetectorOptions()).Decide("kuen", "en").Convert,
                      "userWord: without the dictionary kuen is converted (baseline)", "");
                AppConfig userCfg = new AppConfig();
                userCfg.UserWords.Add("Kuen");
                userCfg.Normalize();
                Detector userDet = new Detector(models, DetectorOptions.FromConfig(userCfg));
                Decision dUser = userDet.Decide("kuen", "en");
                Check(!dUser.Convert && dUser.Reason == "user-word",
                      "userWord: a listed word is kept (reason user-word)",
                      "convert=" + dUser.Convert + " reason=" + dUser.Reason);
                Decision dUserUpper = userDet.Decide("KUEN", "en");
                Check(!dUserUpper.Convert && dUserUpper.Reason == "user-word",
                      "userWord: matching is case-insensitive", "reason=" + dUserUpper.Reason);

                // (b) userWords as the conversion target: the word IS converted
                AppConfig targetCfg = new AppConfig();
                targetCfg.UserWords.Add("\u043f\u0440\u0438\u0432\u0435\u0442");
                Detector targetDet = new Detector(models, DetectorOptions.FromConfig(targetCfg));
                Decision dTarget = targetDet.Decide("ghbdtn", "en");
                Check(dTarget.Convert && dTarget.Reason == "user-word-target"
                      && dTarget.Converted == "\u043f\u0440\u0438\u0432\u0435\u0442",
                      "userWord target: converted form listed and typed form not -> convert (reason user-word-target)",
                      "convert=" + dTarget.Convert + " reason=" + dTarget.Reason
                      + " converted=" + Show(dTarget.Converted));
                Check(!targetDet.Decide("\u043f\u0440\u0438\u0432\u0435\u0442", "ru").Convert,
                      "userWord target: the listed word itself is still kept", "");

                // (c) learnedWords behave exactly like userWords
                AppConfig learnedCfg = new AppConfig();
                Check(learnedCfg.LearnWord("  Ghbdtn "), "learnedWords: LearnWord normalizes and stores the word", "");
                Check(!learnedCfg.LearnWord("ghbdtn"), "learnedWords: the same word is not stored twice", "");
                Check(learnedCfg.LearnedWords.Count == 1 && learnedCfg.LearnedWords[0] == "ghbdtn",
                      "learnedWords: stored lowercase, punctuation-trimmed", Show(learnedCfg.LearnedWords[0]));
                Detector learnedDet = new Detector(models, DetectorOptions.FromConfig(learnedCfg));
                Decision dLearned = learnedDet.Decide("ghbdtn", "en");
                Check(!dLearned.Convert && dLearned.Reason == "user-word",
                      "learnedWords: a learned word is kept (reason user-word)", "reason=" + dLearned.Reason);
                Check(learnedDet.Decide("ghbdtn?", "en").Reason == "user-word",
                      "learnedWords: word-key match also covers a punctuation run", "");

                // (d) learning is live through the shared list; SyncFromConfig after a list swap
                AppConfig liveCfg = new AppConfig();
                Detector liveDet = new Detector(models, DetectorOptions.FromConfig(liveCfg));
                Check(liveDet.Decide("ghbdtn", "en").Convert, "live learning: ghbdtn converts before learning", "");
                liveCfg.LearnWord("ghbdtn");
                Check(!liveDet.Decide("ghbdtn", "en").Convert,
                      "live learning: adding the word to the shared list changes the next decision", "");
                AppConfig replacedCfg = liveCfg.Clone();
                replacedCfg.LearnedWords.Clear();
                replacedCfg.LearnWord("\u043f\u0440\u0438\u0432\u0435\u0442");
                liveDet.SyncFromConfig(replacedCfg);
                Check(liveDet.Decide("ghbdtn", "en").Convert
                      && liveDet.Decide("ghbdtn", "en").Reason == "user-word-target",
                      "live learning: SyncFromConfig re-points the lists after the config was replaced", "");

                // (e) short words (2-3 letters): dictionary evidence only
                AppConfig shortCfg = new AppConfig();
                Detector shortDet = new Detector(models, DetectorOptions.FromConfig(shortCfg));
                Decision dShortKeep = shortDet.Decide("ca", "en");
                Check(!dShortKeep.Convert && dShortKeep.Reason == "short-word-keep",
                      "short word: typed is a dictionary word, converted is not -> keep (reason short-word-keep)",
                      "convert=" + dShortKeep.Convert + " reason=" + dShortKeep.Reason);
                Decision dShortConv = shortDet.Decide("njg", "en");
                Check(dShortConv.Convert && dShortConv.Reason == "short-word-convert"
                      && dShortConv.Converted == "\u0442\u043e\u043f",
                      "short word: typed is unknown, converted is a dictionary word -> convert (reason short-word-convert)",
                      "convert=" + dShortConv.Convert + " reason=" + dShortConv.Reason
                      + " converted=" + Show(dShortConv.Converted));
                Decision dShortAmb = shortDet.Decide("\u043c\u0445", "ru");
                Check(dShortAmb.Convert && dShortAmb.Reason == "confident",
                      "short word: both forms are known -> calibrated thresholds decide, not the dictionary rule",
                      "convert=" + dShortAmb.Convert + " reason=" + dShortAmb.Reason);
                Decision dShortNeither = shortDet.Decide("af", "en");
                Check(!dShortNeither.Convert && dShortNeither.Reason == "not-confident",
                      "short word: neither form is known -> calibrated thresholds decide (keep here)",
                      "convert=" + dShortNeither.Convert + " reason=" + dShortNeither.Reason);
                Decision dLongWord = shortDet.Decide("ghbdtn", "en");
                Check(dLongWord.Convert && dLongWord.Reason == "confident",
                      "4+ letter words still use the statistical thresholds (confident)", "reason=" + dLongWord.Reason);
                AppConfig noDictCfg = new AppConfig();
                noDictCfg.UseWordDictionary = false;
                Decision dNoDict = new Detector(models, DetectorOptions.FromConfig(noDictCfg)).Decide("ca", "en");
                Check(dNoDict.Reason != "short-word-keep",
                      "short word: the dictionary rule is off when useWordDictionary=false", "reason=" + dNoDict.Reason);
                AppConfig shortUserCfg = new AppConfig();
                shortUserCfg.UserWords.Add("ca");
                Decision dShortUser = new Detector(models, DetectorOptions.FromConfig(shortUserCfg)).Decide("ca", "en");
                Check(!dShortUser.Convert && dShortUser.Reason == "user-word",
                      "userWord: takes priority over the short-word rule", "reason=" + dShortUser.Reason);

                // (f) learning from a gesture-undo of an auto-correction
                string dictLog = Path.Combine(dictTempDir, "learn.log");
                Logger.Init(dictLog, true);
                long learnClock = 12000000;
                AppConfig learnCfg = new AppConfig();
                learnCfg.Enabled = true;
                learnCfg.Mode = AppConfig.ModeActive;
                learnCfg.LogDecisions = false;
                learnCfg.LearningEnabled = true;
                Detector learnDet = new Detector(models, DetectorOptions.FromConfig(learnCfg));
                RecordingCorrector recLearn = new RecordingCorrector();
                KeyboardPipeline pipeLearn = new KeyboardPipeline(learnCfg, learnDet, recLearn,
                    delegate { return learnClock; }, new GameDetector(learnCfg, new FakeWindowProbe()));
                List<string> learnedEvents = new List<string>();
                pipeLearn.WordLearned += delegate(string w) { learnedEvents.Add(w); };

                FeedLetters(pipeLearn, "ghbdtn", "en", fakeHwnd, null);
                PressVk(pipeLearn, Native.VK_SPACE, false, "en", fakeHwnd, null);
                CheckPlan(recLearn, 0, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru", "learning: auto-correction happened");
                LastSegmentRecord autoSeg = pipeLearn.PeekSegment(fakeHwnd, learnClock);
                Check(autoSeg != null && autoSeg.AutoConverted
                      && autoSeg.SourceText == "ghbdtn" && autoSeg.SourceLayout == "en",
                      "learning: the segment remembers AutoConverted + SourceText",
                      autoSeg == null ? "(null)" : "auto=" + autoSeg.AutoConverted + " src=" + Show(autoSeg.SourceText));
                learnClock += 500;
                DoubleShiftTap(pipeLearn, fakeHwnd, null, learnClock);
                CheckPlan(recLearn, 1, 7, "ghbdtn ", "en", "learning: the gesture undoes the auto-correction");
                Check(learnCfg.LearnedWords.Count == 1 && learnCfg.LearnedWords[0] == "ghbdtn",
                      "learning: the typed word is added to learnedWords",
                      learnCfg.LearnedWords.Count == 0 ? "(empty)" : Show(learnCfg.LearnedWords[0]));
                Check(learnedEvents.Count == 1 && learnedEvents[0] == "ghbdtn",
                      "learning: WordLearned is raised so the tray app persists the config", "events=" + learnedEvents.Count);
                Check(learnDet.Decide("ghbdtn", "en").Reason == "user-word",
                      "learning: the detector blocks the word immediately", "");
                string learnLog = File.Exists(dictLog) ? File.ReadAllText(dictLog, Encoding.UTF8) : "";
                Check(learnLog.Contains("learned: 'ghbdtn' will not be auto-converted again"),
                      "learning: the log line 'learned: ...' is written", "");
                FeedLetters(pipeLearn, "ghbdtn", "en", fakeHwnd, null);
                PressVk(pipeLearn, Native.VK_SPACE, false, "en", fakeHwnd, null);
                Check(recLearn.Retypes.Count == 2,
                      "learning: typing the same word again is not auto-converted", "retypes=" + recLearn.Retypes.Count);
                DoubleShiftTap(pipeLearn, fakeHwnd, null, learnClock);
                Check(recLearn.Retypes.Count == 3 && learnCfg.LearnedWords.Count == 1 && learnedEvents.Count == 1,
                      "learning: a repeated gesture learns the word only once",
                      "retypes=" + recLearn.Retypes.Count + " learned=" + learnCfg.LearnedWords.Count);

                // (g) learning persists in config.json
                string learnedPath = Path.Combine(dictTempDir, "config-learned.json");
                learnCfg.Save(learnedPath);
                AppConfig learnedReloaded = AppConfig.Load(learnedPath);
                Check(learnedReloaded.LearnedWords.Count == 1 && learnedReloaded.LearnedWords[0] == "ghbdtn",
                      "learning: learnedWords persists across save/load", "");
                Check(!learnedReloaded.WasMigrated && learnedReloaded.Version == AppConfig.SchemaVersion,
                      "learning: a v6 config is not migrated again", "version=" + learnedReloaded.Version);

                // (h) learningEnabled=false: no learning, the word converts again
                long offClock = 13000000;
                AppConfig noLearnCfg = new AppConfig();
                noLearnCfg.Enabled = true;
                noLearnCfg.Mode = AppConfig.ModeActive;
                noLearnCfg.LogDecisions = false;
                noLearnCfg.LearningEnabled = false;
                RecordingCorrector recNoLearn = new RecordingCorrector();
                KeyboardPipeline pipeNoLearn = new KeyboardPipeline(noLearnCfg,
                    new Detector(models, DetectorOptions.FromConfig(noLearnCfg)), recNoLearn,
                    delegate { return offClock; }, new GameDetector(noLearnCfg, new FakeWindowProbe()));
                FeedLetters(pipeNoLearn, "ghbdtn", "en", fakeHwnd, null);
                PressVk(pipeNoLearn, Native.VK_SPACE, false, "en", fakeHwnd, null);
                offClock += 500;
                DoubleShiftTap(pipeNoLearn, fakeHwnd, null, offClock);
                Check(recNoLearn.Retypes.Count == 2 && noLearnCfg.LearnedWords.Count == 0,
                      "learning disabled: undoing the correction learns nothing", "learned=" + noLearnCfg.LearnedWords.Count);
                FeedLetters(pipeNoLearn, "ghbdtn", "en", fakeHwnd, null);
                PressVk(pipeNoLearn, Native.VK_SPACE, false, "en", fakeHwnd, null);
                CheckPlan(recNoLearn, 2, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru",
                          "learning disabled: the word is auto-converted again");

                // (i) undoing later than LearnWindowMs does not learn
                long lateClock = 14000000;
                AppConfig lateCfg = new AppConfig();
                lateCfg.Enabled = true;
                lateCfg.Mode = AppConfig.ModeActive;
                lateCfg.LogDecisions = false;
                lateCfg.LearningEnabled = true;
                RecordingCorrector recLate = new RecordingCorrector();
                KeyboardPipeline pipeLate = new KeyboardPipeline(lateCfg,
                    new Detector(models, DetectorOptions.FromConfig(lateCfg)), recLate,
                    delegate { return lateClock; }, new GameDetector(lateCfg, new FakeWindowProbe()));
                FeedLetters(pipeLate, "ghbdtn", "en", fakeHwnd, null);
                PressVk(pipeLate, Native.VK_SPACE, false, "en", fakeHwnd, null);
                lateClock += KeyboardPipeline.LearnWindowMs + 1;
                DoubleShiftTap(pipeLate, fakeHwnd, null, lateClock);
                Check(recLate.Retypes.Count == 2 && lateCfg.LearnedWords.Count == 0,
                      "learning: undoing later than LearnWindowMs learns nothing",
                      "learned=" + lateCfg.LearnedWords.Count);

                // (j) only the segment path learns: toggling a new incomplete word does not
                long bufClock = 15000000;
                AppConfig bufCfg = new AppConfig();
                bufCfg.Enabled = true;
                bufCfg.Mode = AppConfig.ModeActive;
                bufCfg.LogDecisions = false;
                bufCfg.LearningEnabled = true;
                RecordingCorrector recBufLearn = new RecordingCorrector();
                KeyboardPipeline pipeBufLearn = new KeyboardPipeline(bufCfg,
                    new Detector(models, DetectorOptions.FromConfig(bufCfg)), recBufLearn,
                    delegate { return bufClock; }, new GameDetector(bufCfg, new FakeWindowProbe()));
                FeedLetters(pipeBufLearn, "ghbdtn", "en", fakeHwnd, null);
                PressVk(pipeBufLearn, Native.VK_SPACE, false, "en", fakeHwnd, null);
                FeedLetters(pipeBufLearn, "ghb", "en", fakeHwnd, null);
                DoubleShiftTap(pipeBufLearn, fakeHwnd, null, bufClock);
                Check(recBufLearn.Retypes.Count == 2 && bufCfg.LearnedWords.Count == 0,
                      "learning: the buffer path (incomplete word) never learns",
                      "retypes=" + recBufLearn.Retypes.Count + " learned=" + bufCfg.LearnedWords.Count);
                Logger.Init(null, true);

                // (k) config schema v6: dictionary keys and the v5 -> v6 migration
                AppConfig wordsCfg = new AppConfig();
                wordsCfg.UserWords.Add("  Ghbdtn  ");
                wordsCfg.UserWords.Add("ghbdtn");
                wordsCfg.UserWords.Add("");
                wordsCfg.UserWords.Add("Kuen");
                wordsCfg.LearnedWords.Add("  Hello ");
                wordsCfg.LearnedWords.Add(new string('a', WordDictionary.MaxWordLength + 1));
                wordsCfg.Normalize();
                Check(wordsCfg.UserWords.Count == 2 && wordsCfg.UserWords[0] == "ghbdtn"
                      && wordsCfg.UserWords[1] == "kuen",
                      "config: userWords normalized (lowercase, trim), deduped, empties dropped",
                      "count=" + wordsCfg.UserWords.Count);
                Check(wordsCfg.LearnedWords.Count == 1 && wordsCfg.LearnedWords[0] == "hello",
                      "config: learnedWords normalized and over-long words dropped",
                      "count=" + wordsCfg.LearnedWords.Count);
                Check(wordsCfg.LearningEnabled, "config: learningEnabled defaults to true", "");

                string v5Path = Path.Combine(dictTempDir, "config-v5.json");
                File.WriteAllText(v5Path,
                    "{\"version\":5,\"enabled\":false,\"mode\":\"active\",\"autoMinLetters\":3,"
                    + "\"doubleShiftWindowMs\":350,\"excludedProcesses\":[\"notepad.exe\"],"
                    + "\"maxAutoRetypeLength\":33}",
                    new UTF8Encoding(false));
                AppConfig migratedV5 = AppConfig.Load(v5Path);
                Check(migratedV5.Version == AppConfig.SchemaVersion && migratedV5.WasMigrated,
                      "config v5 -> v6 migration bumps the schema and flags a re-save",
                      "version=" + migratedV5.Version);
                Check(!migratedV5.Enabled && migratedV5.Mode == AppConfig.ModeActive
                      && migratedV5.AutoMinLetters == 3 && migratedV5.DoubleShiftWindowMs == 350
                      && migratedV5.MaxAutoRetypeLength == 33 && migratedV5.ExcludedProcesses.Count == 1,
                      "config v5 -> v6 migration preserves the existing settings", "");
                Check(migratedV5.UserWords.Count == 0 && migratedV5.LearnedWords.Count == 0
                      && migratedV5.LearningEnabled,
                      "config v5 -> v6 migration starts with empty dictionaries and learningEnabled=true", "");
                migratedV5.LearnWord("ghbdtn");
                string v6Path = Path.Combine(dictTempDir, "config-v6.json");
                migratedV5.Save(v6Path);
                string v6Text = File.ReadAllText(v6Path, Encoding.UTF8);
                Check(v6Text.Contains("\"version\": " + AppConfig.SchemaVersion)
                      && v6Text.Contains("\"userWords\"") && v6Text.Contains("\"learnedWords\"")
                      && v6Text.Contains("\"learningEnabled\""),
                      "config v6 writes version/userWords/learnedWords/learningEnabled", "");
                AppConfig reloadedV6 = AppConfig.Load(v6Path);
                Check(!reloadedV6.WasMigrated && reloadedV6.LearnedWords.Count == 1
                      && reloadedV6.LearnedWords[0] == "ghbdtn",
                      "config v6 reload keeps learnedWords and does not migrate again", "");

                // (l) settings dialog: userWords parsing, learningEnabled checkbox, clear button
                try
                {
                    AppConfig dlgWordsCfg = new AppConfig();
                    dlgWordsCfg.UserWords.Add("kuen");
                    dlgWordsCfg.LearnedWords.Add("ghbdtn");
                    using (SettingsForm form2 = new SettingsForm(dlgWordsCfg, models))
                    {
                        bool title2Ok = false;
                        for (int ci = 0; ci < form2.Controls.Count; ci++)
                        {
                            Label lbl = form2.Controls[ci] as Label;
                            if (lbl != null && lbl.Text != null && lbl.Text.Contains("0.8")) title2Ok = true;
                        }
                        Check(title2Ok, "settings dialog: version title is 0.8", form2.Text);
                        System.Reflection.FieldInfo fiWords = typeof(SettingsForm).GetField("_txtUserWords",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        System.Reflection.FieldInfo fiLearn = typeof(SettingsForm).GetField("_chkLearning",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        System.Reflection.FieldInfo fiClear = typeof(SettingsForm).GetField("_btnClearLearned",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        Check(fiWords != null && fiLearn != null && fiClear != null,
                              "settings dialog: user dictionary controls exist", "");
                        ((System.Windows.Forms.TextBox)fiWords.GetValue(form2)).Text = "  Kuen \r\n\r\n ghost ";
                        ((System.Windows.Forms.CheckBox)fiLearn.GetValue(form2)).Checked = false;
                        Check(((System.Windows.Forms.Button)fiClear.GetValue(form2)).Text == "Clear learned words",
                              "settings dialog: 'Clear learned words' button exists", "");
                        System.Reflection.MethodInfo clear = typeof(SettingsForm).GetMethod("ClearLearnedWords",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        clear.Invoke(form2, null);
                        System.Reflection.MethodInfo save = typeof(SettingsForm).GetMethod("SaveAndClose",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        save.Invoke(form2, null);
                        Check(form2.Result.UserWords.Count == 2 && form2.Result.UserWords[0] == "kuen"
                              && form2.Result.UserWords[1] == "ghost",
                              "settings dialog: userWords text parsed and normalized",
                              "count=" + form2.Result.UserWords.Count);
                        Check(!form2.Result.LearningEnabled,
                              "settings dialog: learningEnabled saved from the checkbox", "");
                        Check(form2.Result.LearnedWords.Count == 0,
                              "settings dialog: 'Clear learned words' empties learnedWords", "");
                    }
                }
                catch (Exception ex)
                {
                    Check(false, "settings dialog: user dictionary controls work", ex.GetType().Name + ": " + ex.Message);
                }
            }
            finally
            {
                Logger.Init(null, true);
                try { if (Directory.Exists(dictTempDir)) Directory.Delete(dictTempDir, true); } catch { }
            }

            // ---- [7/12] word buffer behaviour ----
            Console.WriteLine();
            Console.WriteLine("[7/12] word buffer (pipeline state machine, no hook installed)");
            Mark("word buffer");
            WordBuffer wb = new WordBuffer();
            string word = "ghbdtn";
            for (int i = 0; i < word.Length; i++) wb.Append(word[i], "en");
            Check(wb.Text == "ghbdtn", "buffer accumulates keys", Show(wb.Text));
            Check(wb.StartLayout == "en", "buffer remembers start layout", wb.StartLayout);
            Check(wb.CanConvert, "buffer convertable", "");
            wb.Backspace();
            Check(wb.Text == "ghbdt", "backspace removes last char", Show(wb.Text));
            wb.Reset();
            Check(wb.Text.Length == 0 && wb.StartLayout == null && !wb.Dropped, "reset clears buffer", "");
            for (int i = 0; i < WordBuffer.MaxLength + 5; i++) wb.Append('a', "en");
            Check(wb.Dropped && !wb.CanConvert, "overflowing word is dropped (no giant retype)", "len=" + wb.Text.Length);
            wb.Reset();
            Check(!wb.Dropped, "reset clears overflow flag", "");

            // ---- [8/12] JSON + hotkey parsing ----
            Console.WriteLine();
            Console.WriteLine("[8/12] JSON reader/writer and hotkey parsing");
            Mark("JSON + hotkeys");
            string js = "{\"a\":[1,2.5,true,null,\"x\\n\\\"y\\\"\"],\"b\":{\"c\":-3e2},\"d\":\"\\u0439\"}";
            object parsed = Json.Parse(js);
            Dictionary<string, object> root = Json.AsObject(parsed);
            Check(root != null && root.Count == 3, "json object parsed", "");
            List<object> arr = Json.GetArray(root, "a");
            Check(arr != null && arr.Count == 5, "json array parsed", "");
            Check(arr != null && (string)arr[4] == "x\n\"y\"", "json escapes decoded", "");
            Check(root != null && Json.GetString(root, "d", "") == "\u0439", "json \\u escape decoded", "");
            Check(root != null && Math.Abs(Json.GetDouble(root, "b", 0) - 0) == 0 && Json.GetDouble(Json.AsObject(root["b"]), "c", 0) == -300, "json numbers parsed", "");
            string round = Json.SerializePretty(parsed);
            Check(Json.Serialize(Json.Parse(round)) == Json.Serialize(parsed), "json serialize/parse roundtrip", "");
            Check(Json.Serialize(Json.Parse("[]")) == "[]" && Json.Serialize(Json.Parse("{}")) == "{}", "json empty containers", "");

            uint mods, vk;
            Check(HotkeyWindow.ParseHotkey("Ctrl+Shift+F11", out mods, out vk)
                  && mods == (Native.MOD_CONTROL | Native.MOD_SHIFT) && vk == 0x7A, "parse Ctrl+Shift+F11", "");
            Check(HotkeyWindow.ParseHotkey("Alt+Shift+K", out mods, out vk)
                  && mods == (Native.MOD_ALT | Native.MOD_SHIFT) && vk == (uint)'K', "parse Alt+Shift+K", "");
            Check(!HotkeyWindow.ParseHotkey("Ctrl+Shift", out mods, out vk), "reject hotkey without key", "");
            Check(!HotkeyWindow.ParseHotkey("F25", out mods, out vk), "reject F25", "");
            Check(!HotkeyWindow.ParseHotkey("Ctrl+NoSuchKey", out mods, out vk), "reject unknown key name", "");

            // ---- [9/12] pipeline integration (simulated key events) ----
            Console.WriteLine();
            Console.WriteLine("[9/12] pipeline integration (simulated key events; hook not installed, no input sent)");
            Mark("pipeline integration");
            AppConfig pipeCfg = new AppConfig();
            pipeCfg.Enabled = true;
            pipeCfg.Mode = AppConfig.ModeActive;
            pipeCfg.LogDecisions = false;
            // v0.8: these regression tests must not learn words (dedicated learning tests use
            // their own config with learningEnabled=true); otherwise an undone auto-correction
            // here would silently teach the shared detector.
            pipeCfg.LearningEnabled = false;
            Detector pipeDetector = new Detector(models, DetectorOptions.FromConfig(pipeCfg));
            RecordingCorrector rec = new RecordingCorrector();
            KeyboardPipeline pipe = new KeyboardPipeline(pipeCfg, pipeDetector, rec);

            FeedLetters(pipe, "ghbdtn", "en", fakeHwnd, null);
            Check(pipe.CurrentBuffer == "ghbdtn", "buffer tracks an EN-typed word", Show(pipe.CurrentBuffer));
            PressVk(pipe, Native.VK_SPACE, false, "en", fakeHwnd, null);
            CheckPlan(rec, 0, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru", "active: mistyped word converted on space");
            Check(pipe.CurrentBuffer.Length == 0, "buffer reset after terminator", "");

            FeedLetters(pipe, "hello", "en", fakeHwnd, null);
            PressVk(pipe, Native.VK_SPACE, false, "en", fakeHwnd, null);
            Check(rec.Retypes.Count == 1, "active: correctly typed EN word is kept", "corrections=" + rec.Retypes.Count);

            FeedLetters(pipe, "ghbdtn", "ru", fakeHwnd, null);
            Check(pipe.CurrentBuffer == "\u043f\u0440\u0438\u0432\u0435\u0442", "RU layout produces a Cyrillic buffer", Show(pipe.CurrentBuffer));
            PressVk(pipe, Native.VK_SPACE, false, "ru", fakeHwnd, null);
            Check(rec.Retypes.Count == 1, "active: valid RU word is kept", "corrections=" + rec.Retypes.Count);

            FeedLetters(pipe, "hello", "ru", fakeHwnd, null);
            PressVk(pipe, Native.VK_SPACE, false, "ru", fakeHwnd, null);
            CheckPlan(rec, 1, 5, "hello", "en", "active: RU-layout mistype converted to EN");

            // backspace edits the buffer
            RecordingCorrector recBs = new RecordingCorrector();
            KeyboardPipeline pipeBs = new KeyboardPipeline(pipeCfg, pipeDetector, recBs);
            FeedLetters(pipeBs, "ghbdtn", "en", fakeHwnd, null);
            pipeBs.HandleKeyDown(Native.VK_BACK, false, false, "en", fakeHwnd, false, null);
            Check(pipeBs.CurrentBuffer == "ghbdt", "backspace removes the last buffered char", Show(pipeBs.CurrentBuffer));
            FeedLetters(pipeBs, "n", "en", fakeHwnd, null);
            PressVk(pipeBs, Native.VK_SPACE, false, "en", fakeHwnd, null);
            CheckPlan(recBs, 0, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru", "correction still matches after backspace");

            // navigation key resets the buffer
            RecordingCorrector recNav = new RecordingCorrector();
            KeyboardPipeline pipeNav = new KeyboardPipeline(pipeCfg, pipeDetector, recNav);
            FeedLetters(pipeNav, "ghb", "en", fakeHwnd, null);
            pipeNav.HandleKeyDown(Native.VK_LEFT, false, false, "en", fakeHwnd, false, null);
            Check(pipeNav.CurrentBuffer.Length == 0, "navigation key resets the buffer", "");
            PressVk(pipeNav, Native.VK_SPACE, false, "en", fakeHwnd, null);
            Check(recNav.Retypes.Count == 0, "no correction after navigation reset", "");

            // shortcut resets the buffer
            RecordingCorrector recShort = new RecordingCorrector();
            KeyboardPipeline pipeShort = new KeyboardPipeline(pipeCfg, pipeDetector, recShort);
            FeedLetters(pipeShort, "ghb", "en", fakeHwnd, null);
            pipeShort.HandleKeyDown(0x47, false, false, "en", fakeHwnd, true, null);
            Check(pipeShort.CurrentBuffer.Length == 0, "Ctrl/Alt/Win shortcut resets the buffer", "");

            // monitor mode never corrects
            AppConfig monCfg = pipeCfg.Clone();
            monCfg.Mode = AppConfig.ModeMonitor;
            RecordingCorrector recMon = new RecordingCorrector();
            KeyboardPipeline pipeMon = new KeyboardPipeline(monCfg, new Detector(models, DetectorOptions.FromConfig(monCfg)), recMon);
            FeedLetters(pipeMon, "ghbdtn", "en", fakeHwnd, null);
            PressVk(pipeMon, Native.VK_SPACE, false, "en", fakeHwnd, null);
            Check(recMon.Retypes.Count == 0 && pipeMon.Decisions > 0, "monitor mode: decision analysed, zero input sent", "decisions=" + pipeMon.Decisions);

            // per-process exclusion
            AppConfig exclCfg = pipeCfg.Clone();
            exclCfg.ExcludedProcesses.Add("notepad.exe");
            RecordingCorrector recExcl = new RecordingCorrector();
            KeyboardPipeline pipeExcl = new KeyboardPipeline(exclCfg, new Detector(models, DetectorOptions.FromConfig(exclCfg)), recExcl);
            FeedLetters(pipeExcl, "ghbdtn", "en", fakeHwnd, "notepad.exe");
            PressVk(pipeExcl, Native.VK_SPACE, false, "en", fakeHwnd, "notepad.exe");
            Check(recExcl.Retypes.Count == 0, "excluded application: no correction", "");
            FeedLetters(pipeExcl, "ghbdtn", "en", fakeHwnd, "chrome.exe");
            PressVk(pipeExcl, Native.VK_SPACE, false, "en", fakeHwnd, "chrome.exe");
            CheckPlan(recExcl, 0, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru", "non-excluded application: correction still applied");

            // punctuation as soft terminator (EN '?' typed for a RU comma)
            RecordingCorrector recPunct = new RecordingCorrector();
            KeyboardPipeline pipePunct = new KeyboardPipeline(pipeCfg, pipeDetector, recPunct);
            FeedLetters(pipePunct, "ghbdtn", "en", fakeHwnd, null);
            bool suppressed = pipePunct.HandleKeyDown(Native.VK_OEM_2, true, false, "en", fakeHwnd, false, null);
            Check(suppressed, "punctuation terminator: original key suppressed when converted", "");
            CheckPlan(recPunct, 0, 6, "\u043f\u0440\u0438\u0432\u0435\u0442,", "ru", "punctuation converted together with the word");

            // regression 0.7 (bug 1): a punctuation key must reach the application when the
            // detector keeps the word, otherwise the symbol disappears until a second press
            RecordingCorrector recKeepP = new RecordingCorrector();
            KeyboardPipeline pipeKeepP = new KeyboardPipeline(pipeCfg, pipeDetector, recKeepP);
            FeedLetters(pipeKeepP, "hello", "en", fakeHwnd, null);
            bool suppKeepP = pipeKeepP.HandleKeyDown(Native.VK_OEM_2, true, false, "en", fakeHwnd, false, null);
            Check(!suppKeepP, "keep decision: punctuation key is not swallowed", "");
            Check(recKeepP.Retypes.Count == 0, "keep decision: nothing is retyped", "retypes=" + recKeepP.Retypes.Count);

            // single letter followed by a shifted symbol (user case: "D" then "!")
            RecordingCorrector recOneL = new RecordingCorrector();
            KeyboardPipeline pipeOneL = new KeyboardPipeline(pipeCfg, pipeDetector, recOneL);
            FeedLetters(pipeOneL, "d", "en", fakeHwnd, null);
            bool suppOneL = pipeOneL.HandleKeyDown(0x31, true, false, "en", fakeHwnd, false, null);
            Check(!suppOneL, "single letter + '!': symbol passes through", "");
            Check(recOneL.Retypes.Count == 0, "single letter + '!': no conversion", "retypes=" + recOneL.Retypes.Count);

            // shifted symbol right after a valid word
            RecordingCorrector recSym = new RecordingCorrector();
            KeyboardPipeline pipeSym = new KeyboardPipeline(pipeCfg, pipeDetector, recSym);
            FeedLetters(pipeSym, "hello", "en", fakeHwnd, null);
            bool suppSym = pipeSym.HandleKeyDown(0x32, true, false, "en", fakeHwnd, false, null);
            Check(!suppSym, "word + '@': symbol passes through", "");

            // monitor mode never swallows a punctuation key
            RecordingCorrector recMonP = new RecordingCorrector();
            KeyboardPipeline pipeMonP = new KeyboardPipeline(monCfg, new Detector(models, DetectorOptions.FromConfig(monCfg)), recMonP);
            FeedLetters(pipeMonP, "ghbdtn", "en", fakeHwnd, null);
            bool suppMonP = pipeMonP.HandleKeyDown(Native.VK_OEM_2, true, false, "en", fakeHwnd, false, null);
            Check(!suppMonP, "monitor mode: punctuation key is not swallowed", "");

            // regression 0.7 (bug 2): a quote typed before the word belongs to the same run
            string quote = "\"";
            RecordingCorrector recLead = new RecordingCorrector();
            KeyboardPipeline pipeLead = new KeyboardPipeline(pipeCfg, pipeDetector, recLead);
            pipeLead.HandleKeyDown(Native.VK_OEM_7, true, false, "en", fakeHwnd, false, null);
            FeedLetters(pipeLead, "ghbdtn", "en", fakeHwnd, null);
            bool leadOk = pipeLead.ToggleLastSegment(fakeHwnd, null);
            Check(leadOk, "leading quote: toggle returns true", "");
            CheckPlan(recLead, 0, 7, LayoutMap.Convert(quote + "ghbdtn", "en", "ru"), "ru",
                      "leading quote converted together with the word (backspaces=7)");
            CheckEq(pipeLead.CurrentBuffer, LayoutMap.Convert(quote + "ghbdtn", "en", "ru"),
                    "buffer holds the whole converted run");

            // leading quote + word auto-converted at the space: gesture restores the exact input
            RecordingCorrector recLead2 = new RecordingCorrector();
            KeyboardPipeline pipeLead2 = new KeyboardPipeline(pipeCfg, pipeDetector, recLead2);
            pipeLead2.HandleKeyDown(Native.VK_OEM_7, true, false, "en", fakeHwnd, false, null);
            FeedLetters(pipeLead2, "ghbdtn", "en", fakeHwnd, null);
            PressVk(pipeLead2, Native.VK_SPACE, false, "en", fakeHwnd, null);
            string convertedWord = LayoutMap.Convert("ghbdtn", "en", "ru");
            int leadBackspaces = 1 + convertedWord.Length + 1;
            pipeLead2.ToggleLastSegment(fakeHwnd, null);
            CheckPlan(recLead2, 1, leadBackspaces, quote + "ghbdtn ", "en",
                      "toggle after auto-conversion restores the exact typed text");

            // stale leading punctuation (word started > 1.5 s later) must not be converted
            long fakeTime = 500000;
            RecordingCorrector recStale = new RecordingCorrector();
            KeyboardPipeline pipeStale = new KeyboardPipeline(pipeCfg, pipeDetector, recStale,
                new Func<long>(delegate { return fakeTime; }), null);
            pipeStale.HandleKeyDown(Native.VK_OEM_7, true, false, "en", fakeHwnd, false, null);
            fakeTime += 6200;
            FeedLetters(pipeStale, "ghbdtn", "en", fakeHwnd, null);
            pipeStale.ToggleLastSegment(fakeHwnd, null);
            CheckPlan(recStale, 0, 6, convertedWord, "ru", "stale leading punctuation is not included");

            // slow typing: first key, a couple of seconds of thinking, then the rest of the word
            long slowTime = 700000;
            RecordingCorrector recSlow = new RecordingCorrector();
            KeyboardPipeline pipeSlow = new KeyboardPipeline(pipeCfg, pipeDetector, recSlow,
                new Func<long>(delegate { return slowTime; }), null);
            pipeSlow.HandleKeyDown(Native.VK_OEM_PERIOD, true, false, "en", fakeHwnd, false, null);
            slowTime += 2500;
            FeedLetters(pipeSlow, "kf", "en", fakeHwnd, null);
            pipeSlow.ToggleLastSegment(fakeHwnd, null);
            CheckPlan(recSlow, 0, 3, LayoutMap.Convert(">kf", "en", "ru"), "ru",
                      "slow typing: the leading '>' still belongs to the word");

            // a lone punctuation sign is still toggle-able on its own
            RecordingCorrector recSolo = new RecordingCorrector();
            KeyboardPipeline pipeSolo = new KeyboardPipeline(pipeCfg, pipeDetector, recSolo);
            pipeSolo.HandleKeyDown(Native.VK_OEM_2, true, false, "en", fakeHwnd, false, null);
            pipeSolo.ToggleLastSegment(fakeHwnd, null);
            CheckPlan(recSolo, 0, 1, LayoutMap.Convert("?", "en", "ru"), "ru", "single '?' toggled on its own");

            // regression 0.7.1: a leading symbol that is a shifted letter of the other layout
            // (user case: '>' + "kf" typed in EN means RU "Юла")
            RecordingCorrector recShiftLead = new RecordingCorrector();
            KeyboardPipeline pipeShiftLead = new KeyboardPipeline(pipeCfg, pipeDetector, recShiftLead);
            pipeShiftLead.HandleKeyDown(Native.VK_OEM_PERIOD, true, false, "en", fakeHwnd, false, null);
            FeedLetters(pipeShiftLead, "kf", "en", fakeHwnd, null);
            PressVk(pipeShiftLead, Native.VK_SPACE, false, "en", fakeHwnd, null);
            string expectedShiftLead = LayoutMap.Convert(">kf", "en", "ru");
            CheckEq(expectedShiftLead, "\u042e\u043b\u0430", "layout table: '>kf' in EN is RU 'Юла'");
            CheckPlan(recShiftLead, 0, 3, expectedShiftLead, "ru",
                      "auto-conversion includes the leading '>' (backspaces=3)");
            pipeShiftLead.ToggleLastSegment(fakeHwnd, null);
            CheckPlan(recShiftLead, 1, 4, ">kf ", "en", "toggle after that restores '>kf '");

            // gesture path: '>' + "kf" then double Left Shift, without pressing a space first
            RecordingCorrector recShiftLead2 = new RecordingCorrector();
            KeyboardPipeline pipeShiftLead2 = new KeyboardPipeline(pipeCfg, pipeDetector, recShiftLead2);
            pipeShiftLead2.HandleKeyDown(Native.VK_OEM_PERIOD, true, false, "en", fakeHwnd, false, null);
            FeedLetters(pipeShiftLead2, "kf", "en", fakeHwnd, null);
            DoubleShiftTap(pipeShiftLead2, fakeHwnd, null, 1000);
            CheckPlan(recShiftLead2, 0, 3, expectedShiftLead, "ru",
                      "double-Shift converts '>' together with the word (no space needed)");

            // disabled pipeline
            AppConfig offCfg = pipeCfg.Clone();
            offCfg.Enabled = false;
            RecordingCorrector recOff = new RecordingCorrector();
            KeyboardPipeline pipeOff = new KeyboardPipeline(offCfg, new Detector(models, DetectorOptions.FromConfig(offCfg)), recOff);
            FeedLetters(pipeOff, "ghbdtn", "en", fakeHwnd, null);
            PressVk(pipeOff, Native.VK_SPACE, false, "en", fakeHwnd, null);
            Check(recOff.Retypes.Count == 0, "disabled: nothing happens", "");

            // max retype guard
            AppConfig smallCfg = pipeCfg.Clone();
            smallCfg.MaxAutoRetypeLength = 5;
            RecordingCorrector recSmall = new RecordingCorrector();
            KeyboardPipeline pipeSmall = new KeyboardPipeline(smallCfg, new Detector(models, DetectorOptions.FromConfig(smallCfg)), recSmall);
            FeedLetters(pipeSmall, "ghbdtn", "en", fakeHwnd, null);
            PressVk(pipeSmall, Native.VK_SPACE, false, "en", fakeHwnd, null);
            Check(recSmall.Retypes.Count == 0, "maxAutoRetypeLength guard skips an over-long word", "");

            // explicit hotkey entry point (Ctrl+Shift+F11): same action as the double-Shift gesture
            RecordingCorrector recHot = new RecordingCorrector();
            KeyboardPipeline pipeHot = new KeyboardPipeline(pipeCfg, pipeDetector, recHot);
            FeedLetters(pipeHot, "ghbdtn", "en", fakeHwnd, null);
            bool hotOk = pipeHot.ToggleLastSegment(fakeHwnd, null);
            Check(hotOk, "hotkey toggle returns true", "");
            CheckPlan(recHot, 0, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru", "hotkey toggle retypes the buffer");

            // ---- [10/12] double Left Shift layout toggle ----
            Console.WriteLine();
            Console.WriteLine("[10/12] double Left Shift layout toggle (simulated key events, no hook, no input)");
            Mark("double-shift toggle");

            // gesture recognition (same detector as v0.2)
            DoubleShiftDetector ds = new DoubleShiftDetector(400);
            Check(!ds.OnKeyDown(Native.VK_LSHIFT, 1000, false), "shift: first press does not trigger", "");
            ds.OnKeyUp(Native.VK_LSHIFT);
            Check(ds.OnKeyDown(Native.VK_LSHIFT, 1200, false), "shift: valid double press triggers", "");

            DoubleShiftDetector dsSlow = new DoubleShiftDetector(400);
            dsSlow.OnKeyDown(Native.VK_LSHIFT, 0, false);
            dsSlow.OnKeyUp(Native.VK_LSHIFT);
            Check(!dsSlow.OnKeyDown(Native.VK_LSHIFT, 500, false), "shift: interval above the window does not trigger", "");

            DoubleShiftDetector dsKey = new DoubleShiftDetector(400);
            dsKey.OnKeyDown(Native.VK_LSHIFT, 0, false);
            dsKey.OnKeyUp(Native.VK_LSHIFT);
            dsKey.OnKeyDown(0x41, 50, false);
            dsKey.OnKeyUp(0x41);
            Check(!dsKey.OnKeyDown(Native.VK_LSHIFT, 100, false), "shift: extra key between taps does not trigger", "");

            DoubleShiftDetector dsCtrl = new DoubleShiftDetector(400);
            dsCtrl.OnKeyDown(Native.VK_LSHIFT, 0, false);
            dsCtrl.OnKeyUp(Native.VK_LSHIFT);
            Check(!dsCtrl.OnKeyDown(Native.VK_LSHIFT, 100, true), "shift: other modifier held does not trigger", "");

            DoubleShiftDetector dsTriple = new DoubleShiftDetector(400);
            dsTriple.OnKeyDown(Native.VK_LSHIFT, 0, false);
            dsTriple.OnKeyUp(Native.VK_LSHIFT);
            bool pair1 = dsTriple.OnKeyDown(Native.VK_LSHIFT, 100, false);
            dsTriple.OnKeyUp(Native.VK_LSHIFT);
            bool pair2 = dsTriple.OnKeyDown(Native.VK_LSHIFT, 150, false);
            Check(pair1 && !pair2 && dsTriple.TriggerCount == 1, "shift: triple tap triggers only once", "count=" + dsTriple.TriggerCount);

            // common active-mode harness
            long toggleClock = 7000000;
            AppConfig toggleCfg = pipeCfg.Clone();
            toggleCfg.DoubleShiftConvertEnabled = true;
            toggleCfg.DoubleShiftWindowMs = 400;
            toggleCfg.SegmentConvertTimeoutMs = 60000;
            toggleCfg.LogDecisions = false;
            RecordingCorrector recT = new RecordingCorrector();
            KeyboardPipeline pipeT = new KeyboardPipeline(toggleCfg,
                new Detector(models, DetectorOptions.FromConfig(toggleCfg)), recT,
                delegate { return toggleClock; }, new GameDetector(toggleCfg, new FakeWindowProbe()));

            // (1) path (a): current buffer, no terminator yet
            FeedLetters(pipeT, "ghb", "en", fakeHwnd, null);
            Check(pipeT.CurrentBuffer == "ghb", "toggle (buffer): buffer before the gesture", Show(pipeT.CurrentBuffer));
            DoubleShiftTap(pipeT, fakeHwnd, null, toggleClock);
            CheckPlan(recT, 0, 3, "\u043f\u0440\u0438", "ru", "toggle (buffer): backspaces=len(buffer), target=other layout");
            CheckPlanOrder(recT, 0, 3, "\u043f\u0440\u0438", "ru", "toggle (buffer): replay order Backspace -> layout -> text");
            Check(pipeT.CurrentBuffer == "\u043f\u0440\u0438" && pipeT.CurrentBufferLayout == "ru",
                  "toggle (buffer): buffer and its layout are updated", Show(pipeT.CurrentBuffer) + "/" + pipeT.CurrentBufferLayout);
            FeedLetters(pipeT, "dtn", "ru", fakeHwnd, null);
            Check(pipeT.CurrentBuffer == "\u043f\u0440\u0438\u0432\u0435\u0442",
                  "toggle (buffer): typing continues in the converted layout", Show(pipeT.CurrentBuffer));
            PressVk(pipeT, Native.VK_SPACE, false, "ru", fakeHwnd, null);
            Check(recT.Retypes.Count == 1, "toggle (buffer): the following evaluation keeps the word", "retypes=" + recT.Retypes.Count);

            // (2) path (b) on the just-completed segment, then toggled back
            DoubleShiftTap(pipeT, fakeHwnd, null, toggleClock);
            CheckPlan(recT, 1, 7, "ghbdtn ", "en", "toggle (segment): backspaces=len(word)+len(separator), separator re-emitted");
            CheckPlanOrder(recT, 1, 7, "ghbdtn ", "en", "toggle (segment): replay order Backspace -> layout -> text");
            DoubleShiftTap(pipeT, fakeHwnd, null, toggleClock);
            CheckPlan(recT, 2, 7, "\u043f\u0440\u0438\u0432\u0435\u0442 ", "ru", "toggle (segment): a second gesture toggles back");

            // (3) auto-correction then gesture -> exactly what the user typed
            long toggleClock2 = 8000000;
            RecordingCorrector recT2 = new RecordingCorrector();
            KeyboardPipeline pipeT2 = new KeyboardPipeline(toggleCfg,
                new Detector(models, DetectorOptions.FromConfig(toggleCfg)), recT2,
                delegate { return toggleClock2; }, new GameDetector(toggleCfg, new FakeWindowProbe()));
            FeedLetters(pipeT2, "ghbdtn", "en", fakeHwnd, null);
            PressVk(pipeT2, Native.VK_SPACE, false, "en", fakeHwnd, null);
            CheckPlan(recT2, 0, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru", "toggle: auto-correction happened first");
            DoubleShiftTap(pipeT2, fakeHwnd, null, toggleClock2);
            CheckPlan(recT2, 1, 7, "ghbdtn ", "en", "toggle after auto-correction: exactly the user's original text");

            // (4) correctly typed word (no auto-correction) also toggles
            long toggleClock3 = 8100000;
            RecordingCorrector recT3 = new RecordingCorrector();
            KeyboardPipeline pipeT3 = new KeyboardPipeline(toggleCfg,
                new Detector(models, DetectorOptions.FromConfig(toggleCfg)), recT3,
                delegate { return toggleClock3; }, new GameDetector(toggleCfg, new FakeWindowProbe()));
            FeedLetters(pipeT3, "ghbdtn", "ru", fakeHwnd, null);
            PressVk(pipeT3, Native.VK_SPACE, false, "ru", fakeHwnd, null);
            Check(recT3.Retypes.Count == 0, "toggle: a correctly typed word is kept", "");
            DoubleShiftTap(pipeT3, fakeHwnd, null, toggleClock3);
            CheckPlan(recT3, 0, 7, "ghbdtn ", "en", "toggle without auto-correction: converts the completed word");
            DoubleShiftTap(pipeT3, fakeHwnd, null, toggleClock3);
            CheckPlan(recT3, 1, 7, "\u043f\u0440\u0438\u0432\u0435\u0442 ", "ru", "toggle without auto-correction: toggles back");

            // (5) non-empty buffer has priority over the last segment
            FeedLetters(pipeT3, "gh", "en", fakeHwnd, null);
            DoubleShiftTap(pipeT3, fakeHwnd, null, toggleClock3);
            CheckPlan(recT3, 2, 2, "\u043f\u0440", "ru", "toggle: a non-empty buffer takes priority over the segment");

            // (6) toggling the buffer twice returns exactly the original text
            long toggleClock4 = 8200000;
            RecordingCorrector recT4 = new RecordingCorrector();
            KeyboardPipeline pipeT4 = new KeyboardPipeline(toggleCfg,
                new Detector(models, DetectorOptions.FromConfig(toggleCfg)), recT4,
                delegate { return toggleClock4; }, new GameDetector(toggleCfg, new FakeWindowProbe()));
            FeedLetters(pipeT4, "ghbdtn", "en", fakeHwnd, null);
            DoubleShiftTap(pipeT4, fakeHwnd, null, toggleClock4);
            CheckPlan(recT4, 0, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru", "toggle (buffer): converts the incomplete word");
            DoubleShiftTap(pipeT4, fakeHwnd, null, toggleClock4);
            CheckPlan(recT4, 1, 6, "ghbdtn", "en", "toggle (buffer) twice: exactly the original text");

            // (7) text without letters is a no-op
            pipeT4.HandleKeyDown(Native.VK_LEFT, false, false, "en", fakeHwnd, false, null);
            FeedLetters(pipeT4, "123", "en", fakeHwnd, null);
            int noLetterBefore = recT4.Retypes.Count;
            DoubleShiftTap(pipeT4, fakeHwnd, null, toggleClock4);
            Check(recT4.Retypes.Count == noLetterBefore, "toggle: text without letters is a no-op", "retypes=" + recT4.Retypes.Count);

            // (8) segment invalidation rules
            long toggleClock5 = 8300000;
            RecordingCorrector recT5 = new RecordingCorrector();
            KeyboardPipeline pipeT5 = new KeyboardPipeline(toggleCfg,
                new Detector(models, DetectorOptions.FromConfig(toggleCfg)), recT5,
                delegate { return toggleClock5; }, new GameDetector(toggleCfg, new FakeWindowProbe()));
            MakeTerminatedSegment(pipeT5, fakeHwnd, toggleClock5);
            Check(pipeT5.PeekSegment(fakeHwnd, toggleClock5) != null, "segment: recorded after a terminator", "");
            FeedLetters(pipeT5, "ab", "en", fakeHwnd, null);
            Check(pipeT5.PeekSegment(fakeHwnd, toggleClock5) != null, "segment: ordinary typing does NOT invalidate it", "");
            Check(pipeT5.PeekSegment((IntPtr)0x00099999, toggleClock5) == null, "segment: belongs to its window only", "");

            pipeT5.NotifyMouseClick();
            Check(pipeT5.PeekSegment(fakeHwnd, toggleClock5) == null, "segment: mouse click invalidates it", "");
            MakeTerminatedSegment(pipeT5, fakeHwnd, toggleClock5);
            pipeT5.HandleKeyDown(Native.VK_LEFT, false, false, "en", fakeHwnd, false, null);
            Check(pipeT5.PeekSegment(fakeHwnd, toggleClock5) == null, "segment: navigation key invalidates it", "");
            MakeTerminatedSegment(pipeT5, fakeHwnd, toggleClock5);
            pipeT5.HandleKeyDown(Native.VK_BACK, false, false, "en", fakeHwnd, false, null);
            Check(pipeT5.PeekSegment(fakeHwnd, toggleClock5) == null, "segment: Backspace invalidates it", "");
            MakeTerminatedSegment(pipeT5, fakeHwnd, toggleClock5);
            pipeT5.HandleKeyDown(Native.VK_ESCAPE, false, false, "en", fakeHwnd, false, null);
            Check(pipeT5.PeekSegment(fakeHwnd, toggleClock5) == null, "segment: Esc invalidates it", "");
            MakeTerminatedSegment(pipeT5, fakeHwnd, toggleClock5);
            pipeT5.HandleKeyDown(0x41, false, false, "en", fakeHwnd, true, null);
            Check(pipeT5.PeekSegment(fakeHwnd, toggleClock5) == null, "segment: Ctrl/Alt/Win combination invalidates it", "");
            MakeTerminatedSegment(pipeT5, fakeHwnd, toggleClock5);
            pipeT5.NotifyFocusChanged();
            Check(pipeT5.PeekSegment(fakeHwnd, toggleClock5) == null, "segment: focus/window change invalidates it", "");
            MakeTerminatedSegment(pipeT5, fakeHwnd, toggleClock5);
            Check(pipeT5.PeekSegment(fakeHwnd, toggleClock5 + 60001) == null, "segment: expires after segmentConvertTimeoutMs", "");

            // (9) game window: nothing is converted
            AppConfig gameToggleCfg = toggleCfg.Clone();
            gameToggleCfg.GameProcesses.Add("steam.exe");
            RecordingCorrector recGT = new RecordingCorrector();
            KeyboardPipeline pipeGT = new KeyboardPipeline(gameToggleCfg,
                new Detector(models, DetectorOptions.FromConfig(gameToggleCfg)), recGT,
                delegate { return toggleClock5; }, new GameDetector(gameToggleCfg, new FakeWindowProbe()));
            FeedLetters(pipeGT, "ghbdtn", "en", fakeHwnd, "steam.exe");
            Check(pipeGT.CurrentBuffer.Length == 0, "toggle: game window is not even buffered", "");
            PressVk(pipeGT, Native.VK_SPACE, false, "en", fakeHwnd, "steam.exe");
            DoubleShiftTap(pipeGT, fakeHwnd, "steam.exe", toggleClock5);
            Check(recGT.Retypes.Count == 0, "toggle: game window never converts", "");

            // (10) monitor mode: log only, never synthesize
            AppConfig monToggleCfg = toggleCfg.Clone();
            monToggleCfg.Mode = AppConfig.ModeMonitor;
            RecordingCorrector recMonT = new RecordingCorrector();
            KeyboardPipeline pipeMonT = new KeyboardPipeline(monToggleCfg,
                new Detector(models, DetectorOptions.FromConfig(monToggleCfg)), recMonT,
                delegate { return toggleClock5; }, new GameDetector(monToggleCfg, new FakeWindowProbe()));
            FeedLetters(pipeMonT, "ghbdtn", "en", fakeHwnd, null);
            PressVk(pipeMonT, Native.VK_SPACE, false, "en", fakeHwnd, null);
            DoubleShiftTap(pipeMonT, fakeHwnd, null, toggleClock5);
            Check(recMonT.Retypes.Count == 0, "monitor: double Shift only logs, no input is synthesized", "");

            // (11) nothing to convert at all is a no-op
            RecordingCorrector recEmpty = new RecordingCorrector();
            KeyboardPipeline pipeEmpty = new KeyboardPipeline(toggleCfg,
                new Detector(models, DetectorOptions.FromConfig(toggleCfg)), recEmpty,
                delegate { return toggleClock5; }, new GameDetector(toggleCfg, new FakeWindowProbe()));
            DoubleShiftTap(pipeEmpty, fakeHwnd, null, toggleClock5);
            Check(recEmpty.Retypes.Count == 0, "toggle: nothing to convert is a no-op", "");

            // (12) Ctrl+Shift+1 / tray use the same action as the gesture
            long toggleClock6 = 8400000;
            RecordingCorrector recT6 = new RecordingCorrector();
            KeyboardPipeline pipeT6 = new KeyboardPipeline(toggleCfg,
                new Detector(models, DetectorOptions.FromConfig(toggleCfg)), recT6,
                delegate { return toggleClock6; }, new GameDetector(toggleCfg, new FakeWindowProbe()));
            FeedLetters(pipeT6, "ghbdtn", "en", fakeHwnd, null);
            bool hotToggle = pipeT6.ToggleLastSegment(fakeHwnd, null);
            Check(hotToggle, "toggle: hotkey entry point returns true", "");
            CheckPlan(recT6, 0, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru", "toggle: Ctrl+Shift+1 is the same action as the gesture");

            // (13) single punctuation sign becomes a toggleable segment ("&" EN <-> "?" RU)
            long toggleClock7 = 8500000;
            RecordingCorrector recT7 = new RecordingCorrector();
            KeyboardPipeline pipeT7 = new KeyboardPipeline(toggleCfg,
                new Detector(models, DetectorOptions.FromConfig(toggleCfg)), recT7,
                delegate { return toggleClock7; }, new GameDetector(toggleCfg, new FakeWindowProbe()));
            pipeT7.HandleKeyDown(0x37, true, false, "en", fakeHwnd, false, null, false, toggleClock7); // Shift+7 = '&'
            LastSegmentRecord signSeg = pipeT7.PeekSegment(fakeHwnd, toggleClock7);
            Check(pipeT7.CurrentBuffer.Length == 0, "single sign: buffer stays empty", "");
            Check(signSeg != null && signSeg.Text == "&" && signSeg.Layout == "en" && (signSeg.Separator ?? "") == "",
                  "single sign: punctuation creates a segment", signSeg == null ? "(null)" : signSeg.Text + "/" + signSeg.Layout);
            DoubleShiftTap(pipeT7, fakeHwnd, null, toggleClock7);
            CheckPlan(recT7, 0, 1, "?", "ru", "single sign: '&' (EN) toggled to '?' (RU)");
            CheckPlanOrder(recT7, 0, 1, "?", "ru", "single sign: replay order Backspace -> layout -> text");
            DoubleShiftTap(pipeT7, fakeHwnd, null, toggleClock7);
            CheckPlan(recT7, 1, 1, "&", "en", "single sign: second gesture returns '&'");

            // (14) word + "&" -> word + "?"
            long toggleClock8 = 8600000;
            RecordingCorrector recT8 = new RecordingCorrector();
            KeyboardPipeline pipeT8 = new KeyboardPipeline(toggleCfg,
                new Detector(models, DetectorOptions.FromConfig(toggleCfg)), recT8,
                delegate { return toggleClock8; }, new GameDetector(toggleCfg, new FakeWindowProbe()));
            FeedLetters(pipeT8, "hello", "en", fakeHwnd, null);
            pipeT8.HandleKeyDown(0x37, true, false, "en", fakeHwnd, false, null, false, toggleClock8);
            LastSegmentRecord wordSignSeg = pipeT8.PeekSegment(fakeHwnd, toggleClock8);
            Check(wordSignSeg != null && wordSignSeg.Text == "hello&" && wordSignSeg.Layout == "en",
                  "word+sign: segment is word and sign in one piece", wordSignSeg == null ? "(null)" : wordSignSeg.Text);
            DoubleShiftTap(pipeT8, fakeHwnd, null, toggleClock8);
            CheckPlan(recT8, 0, 6, "\u0440\u0443\u0434\u0434\u0449?", "ru", "word+sign: converted word and sign together");
            DoubleShiftTap(pipeT8, fakeHwnd, null, toggleClock8);
            CheckPlan(recT8, 1, 6, "hello&", "en", "word+sign: toggles back to the original");

            // (15) digits are layout-independent: the toggle is a no-op
            long toggleClock9 = 8700000;
            RecordingCorrector recT9 = new RecordingCorrector();
            KeyboardPipeline pipeT9 = new KeyboardPipeline(toggleCfg,
                new Detector(models, DetectorOptions.FromConfig(toggleCfg)), recT9,
                delegate { return toggleClock9; }, new GameDetector(toggleCfg, new FakeWindowProbe()));
            pipeT9.HandleKeyDown(0x37, false, false, "en", fakeHwnd, false, null, false, toggleClock9); // '7'
            Check(pipeT9.CurrentBuffer == "7", "digit: is in the buffer", Show(pipeT9.CurrentBuffer));
            DoubleShiftTap(pipeT9, fakeHwnd, null, toggleClock9);
            Check(recT9.Retypes.Count == 0, "digit buffer: toggle is a no-op", "");
            PressVk(pipeT9, Native.VK_SPACE, false, "en", fakeHwnd, null);
            LastSegmentRecord digitSeg = pipeT9.PeekSegment(fakeHwnd, toggleClock9);
            Check(digitSeg != null && digitSeg.Text == "7", "digit: completed segment recorded",
                  digitSeg == null ? "(null)" : digitSeg.Text);
            DoubleShiftTap(pipeT9, fakeHwnd, null, toggleClock9);
            Check(recT9.Retypes.Count == 0, "digit segment: toggle is a no-op", "");

            // (16) a sign typed after an auto-correction becomes the new toggleable segment
            long toggleClock10 = 8800000;
            RecordingCorrector recT10 = new RecordingCorrector();
            KeyboardPipeline pipeT10 = new KeyboardPipeline(toggleCfg,
                new Detector(models, DetectorOptions.FromConfig(toggleCfg)), recT10,
                delegate { return toggleClock10; }, new GameDetector(toggleCfg, new FakeWindowProbe()));
            FeedLetters(pipeT10, "ghbdtn", "en", fakeHwnd, null);
            PressVk(pipeT10, Native.VK_SPACE, false, "en", fakeHwnd, null); // auto-corrected to "?.."
            CheckPlan(recT10, 0, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru", "sign after auto-correction: correction happened");
            pipeT10.HandleKeyDown(0x37, true, false, "en", fakeHwnd, false, null, false, toggleClock10);
            LastSegmentRecord sign2 = pipeT10.PeekSegment(fakeHwnd, toggleClock10);
            Check(sign2 != null && sign2.Text == "&" && sign2.Layout == "en",
                  "sign after auto-correction: new punctuation segment", sign2 == null ? "(null)" : sign2.Text);
            DoubleShiftTap(pipeT10, fakeHwnd, null, toggleClock10);
            CheckPlan(recT10, 1, 1, "?", "ru", "sign after auto-correction: '&' toggled to '?'");
            DoubleShiftTap(pipeT10, fakeHwnd, null, toggleClock10);
            CheckPlan(recT10, 2, 1, "&", "en", "sign after auto-correction: toggles back");

            // (17) detailed no-op reasons: no segment / other window / expired
            LastSegmentManager reasonMgr = new LastSegmentManager();
            reasonMgr.TimeoutMs = 60000;
            string whyNot;
            Check(reasonMgr.PeekEx(fakeHwnd, 1000, out whyNot) == null && whyNot.Contains("no segment"),
                  "no-op reason: no segment recorded", whyNot);
            reasonMgr.Record(fakeHwnd, "&", "en", "", 5000);
            Check(reasonMgr.PeekEx((IntPtr)0x00099999, 6000, out whyNot) == null && whyNot.Contains("another window"),
                  "no-op reason: other window", whyNot);
            Check(reasonMgr.PeekEx(fakeHwnd, 65001, out whyNot) == null && whyNot.Contains("expired"),
                  "no-op reason: expired", whyNot);

            // (18) segment is still recorded after a layout mismatch or a too-long word
            long toggleClock11 = 8900000;
            RecordingCorrector recT11 = new RecordingCorrector();
            AppConfig segCfg = toggleCfg.Clone();
            KeyboardPipeline pipeT11 = new KeyboardPipeline(segCfg,
                new Detector(models, DetectorOptions.FromConfig(segCfg)), recT11,
                delegate { return toggleClock11; }, new GameDetector(segCfg, new FakeWindowProbe()));
            FeedLetters(pipeT11, "ghb", "en", fakeHwnd, null);
            PressVk(pipeT11, Native.VK_SPACE, false, "ru", fakeHwnd, null); // layout changed mid-word
            LastSegmentRecord mismatchSeg = pipeT11.PeekSegment(fakeHwnd, toggleClock11);
            Check(mismatchSeg != null && mismatchSeg.Text == "ghb" && mismatchSeg.Layout == "en" && mismatchSeg.Separator == " ",
                  "layout mismatch: segment recorded with its original layout",
                  mismatchSeg == null ? "(null)" : mismatchSeg.Text + "/" + mismatchSeg.Layout);
            segCfg.MaxAutoRetypeLength = 3;
            FeedLetters(pipeT11, "ghbdtn", "en", fakeHwnd, null);
            PressVk(pipeT11, Native.VK_SPACE, false, "en", fakeHwnd, null); // too long for auto-correction
            LastSegmentRecord longSeg = pipeT11.PeekSegment(fakeHwnd, toggleClock11);
            Check(longSeg != null && longSeg.Text == "ghbdtn",
                  "too-long auto-correction: segment is still recorded", longSeg == null ? "(null)" : longSeg.Text);

            // ---- [11/12] game auto-detection ----
            Console.WriteLine();
            Console.WriteLine("[11/12] game auto-detection (fake window probe, no real games)");
            Mark("game auto-detection");
            IntPtr gameHwnd = (IntPtr)0x00022222;
            AppConfig gameCfg = new AppConfig();
            gameCfg.LogDecisions = false;
            FakeWindowProbe probe = new FakeWindowProbe();
            GameDetector gd = new GameDetector(gameCfg, probe);
            string reason;
            Check(gd.IsGame(fakeHwnd, "steam.exe", out reason), "game by process name (steam.exe)", reason);
            Check(gd.IsGame(fakeHwnd, "EpicGamesLauncher.exe", out reason), "game by process name (EpicGamesLauncher.exe)", reason);
            Check(gd.IsGame(fakeHwnd, "EasyAntiCheat_EOS.exe", out reason), "game by anti-cheat pattern (easyanticheat*)", reason);
            Check(gd.IsGame(fakeHwnd, "vgc.exe", out reason), "game by process name (vgc.exe)", reason);
            Check(!gd.IsGame(fakeHwnd, "notepad.exe", out reason), "ordinary app is not a game", reason);
            gameCfg.AddGameProcess("mygame.exe");
            Check(gd.IsGame(fakeHwnd, "mygame.exe", out reason), "manual gameProcesses list works", reason);
            gameCfg.RemoveGameProcess("mygame.exe");
            Check(!gd.IsGame(fakeHwnd, "mygame.exe", out reason), "manual gameProcesses removal works", reason);

            probe.SetFullscreen(gameHwnd, 1920, 1080, false);
            Check(gd.IsGame(gameHwnd, "unknown-indie.exe", out reason), "fullscreen borderless window is a game", reason);
            Check(!gd.IsGame(gameHwnd, "chrome.exe", out reason), "Chrome F11 fullscreen is NOT a game", reason);
            Check(!gd.IsGame(gameHwnd, "explorer.exe", out reason), "explorer desktop is NOT a game", reason);
            probe.SetWindow(gameHwnd, 0, 0, 1920, 1080, 1920, 1080, true, true);
            Check(!gd.IsGame(gameHwnd, "unknown-indie.exe", out reason), "captioned fullscreen is NOT a game", reason);
            probe.SetWindow(gameHwnd, 100, 100, 800, 600, 1920, 1080, false, true);
            Check(!gd.IsGame(gameHwnd, "unknown-indie.exe", out reason), "windowed app is NOT a game", reason);

            AppConfig noAuto = new AppConfig();
            noAuto.GameAutoDetect = false;
            Check(!new GameDetector(noAuto, probe).IsGame(fakeHwnd, "steam.exe", out reason), "gameAutoDetect=false disables detection", reason);
            AppConfig noFs = new AppConfig();
            noFs.GameFullscreenHeuristic = false;
            probe.SetFullscreen(gameHwnd, 1920, 1080, false);
            Check(!new GameDetector(noFs, probe).IsGame(gameHwnd, "unknown-indie.exe", out reason), "gameFullscreenHeuristic=false disables the heuristic", reason);
            Check(new GameDetector(noFs, probe).IsGame(fakeHwnd, "steam.exe", out reason), "process-name list still works with the heuristic off", reason);
            AppConfig customBrowser = new AppConfig();
            customBrowser.BrowserWhitelist.Add("mybrowser");
            Check(!new GameDetector(customBrowser, probe).IsGame(gameHwnd, "mybrowser.exe", out reason), "custom browser whitelist is respected", reason);
            Check(gd.ShouldLogOnce("steam.exe") && !gd.ShouldLogOnce("steam.exe"), "game skip is logged once per process", "");

            // pipeline integration: games are not even buffered
            AppConfig gamePipeCfg = pipeCfg.Clone();
            gamePipeCfg.GameProcesses.Add("steam.exe");
            gamePipeCfg.LogDecisions = false;
            RecordingCorrector recGame = new RecordingCorrector();
            KeyboardPipeline pipeGame = new KeyboardPipeline(gamePipeCfg,
                new Detector(models, DetectorOptions.FromConfig(gamePipeCfg)), recGame, null,
                new GameDetector(gamePipeCfg, new FakeWindowProbe()));
            FeedLetters(pipeGame, "ghbdtn", "en", fakeHwnd, "steam.exe");
            PressVk(pipeGame, Native.VK_SPACE, false, "en", fakeHwnd, "steam.exe");
            Check(pipeGame.CurrentBuffer.Length == 0, "game: buffer is not even tracked", "");
            Check(recGame.Retypes.Count == 0 && pipeGame.Decisions == 0, "game: no decisions and no input", "");
            FeedLetters(pipeGame, "ghbdtn", "en", fakeHwnd, "chrome.exe");
            PressVk(pipeGame, Native.VK_SPACE, false, "en", fakeHwnd, "chrome.exe");
            CheckPlan(recGame, 0, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru", "non-game window in the same pipeline still converts");

            // ---- [12/12] hook unload in games + manual pause (fake hook) ----
            Console.WriteLine();
            Console.WriteLine("[12/12] hook unload in games + manual pause (fake hook, a real WH_KEYBOARD_LL is never installed)");
            Mark("hook suspend/pause");

            long hookClock = 9000000;
            AppConfig hookCfg = new AppConfig();
            hookCfg.Enabled = true;
            hookCfg.Mode = AppConfig.ModeActive;
            hookCfg.LogDecisions = false;
            hookCfg.GameAutoDetect = true;
            hookCfg.PauseHookInGames = true;
            hookCfg.PauseHookInGamesPollMs = 500;
            hookCfg.GameProcesses.Add("steam.exe");
            FakeWindowProbe hookProbe = new FakeWindowProbe();
            FakeKeyboardHook fakeHook = new FakeKeyboardHook();
            KeyboardPipeline hookPipe = new KeyboardPipeline(hookCfg,
                new Detector(models, DetectorOptions.FromConfig(hookCfg)), new RecordingCorrector(),
                delegate { return hookClock; }, new GameDetector(hookCfg, hookProbe), fakeHook);
            Check(fakeHook.InstallCount == 0 && fakeHook.UninstallCount == 0,
                  "fake hook: nothing is installed before Install()", "");
            Check(hookPipe.Install() && fakeHook.Installed && fakeHook.InstallCount == 1,
                  "hook installed through the abstraction", "installs=" + fakeHook.InstallCount);
            Check(hookPipe.Installed, "pipeline reports the hook as installed", "");

            hookClock += 1000;
            Check(hookPipe.EvaluateForegroundForTest(fakeHwnd, "steam.exe"),
                  "game in focus changes the hook state", "");
            Check(!fakeHook.Installed && fakeHook.UninstallCount == 1,
                  "game in focus => hook FULLY unloaded", "uninstalls=" + fakeHook.UninstallCount);
            Check(hookPipe.GameInFocus, "pipeline remembers that a game is in focus", "");

            hookClock += 10;
            Check(!hookPipe.EvaluateForegroundForTest(fakeHwnd, "steam.exe"),
                  "same game verdict does not toggle the hook again", "");
            hookClock += 10;
            Check(!hookPipe.EvaluateForegroundForTest(fakeHwnd, "notepad.exe"),
                  "rate limit: leaving the game within poll ms does not flicker", "installs=" + fakeHook.InstallCount);
            hookClock += 600;
            Check(hookPipe.EvaluateForegroundForTest(fakeHwnd, "notepad.exe") && fakeHook.Installed
                  && fakeHook.InstallCount == 2,
                  "hook resumed after the game lost focus", "installs=" + fakeHook.InstallCount);

            // fullscreen borderless game with an unknown process name
            long hookClock2 = 9200000;
            FakeWindowProbe fsProbe = new FakeWindowProbe();
            IntPtr fsHwnd = (IntPtr)0x00044444;
            fsProbe.SetFullscreen(fsHwnd, 1920, 1080, false);
            AppConfig fsCfg = hookCfg.Clone();
            fsCfg.GameProcesses.Clear();
            FakeKeyboardHook fakeHook2 = new FakeKeyboardHook();
            KeyboardPipeline fsPipe = new KeyboardPipeline(fsCfg,
                new Detector(models, DetectorOptions.FromConfig(fsCfg)), new RecordingCorrector(),
                delegate { return hookClock2; }, new GameDetector(fsCfg, fsProbe), fakeHook2);
            fsPipe.Install();
            hookClock2 += 1000;
            Check(fsPipe.EvaluateForegroundForTest(fsHwnd, "unknown-indie.exe") && !fakeHook2.Installed,
                  "fullscreen borderless game => hook unloaded", "uninstalls=" + fakeHook2.UninstallCount);
            hookClock2 += 1000;
            Check(fsPipe.EvaluateForegroundForTest(fakeHwnd, "notepad.exe") && fakeHook2.Installed,
                  "hook returned after leaving the fullscreen game", "installs=" + fakeHook2.InstallCount);

            // manual pause from the tray
            int unBefore = fakeHook2.UninstallCount;
            fsPipe.SetManualPause(true);
            Check(fsPipe.ManualPaused && !fakeHook2.Installed && fakeHook2.UninstallCount == unBefore + 1,
                  "manual pause unloads the hook", "");
            hookClock2 += 5000;
            int inBefore = fakeHook2.InstallCount;
            Check(!fsPipe.EvaluateForegroundForTest(fakeHwnd, "notepad.exe") && fakeHook2.InstallCount == inBefore,
                  "paused: focus changes do not install the hook", "");
            fsPipe.SetManualPause(false);
            Check(!fsPipe.ManualPaused && fakeHook2.Installed && fakeHook2.InstallCount == inBefore + 1,
                  "manual resume installs the hook again", "");

            // pauseHookInGames=false: old behavior — the hook stays installed
            AppConfig noPauseCfg = hookCfg.Clone();
            noPauseCfg.PauseHookInGames = false;
            long hookClock3 = 9300000;
            FakeKeyboardHook fakeHook3 = new FakeKeyboardHook();
            KeyboardPipeline noPausePipe = new KeyboardPipeline(noPauseCfg,
                new Detector(models, DetectorOptions.FromConfig(noPauseCfg)), new RecordingCorrector(),
                delegate { return hookClock3; }, new GameDetector(noPauseCfg, new FakeWindowProbe()), fakeHook3);
            noPausePipe.Install();
            hookClock3 += 1000;
            noPausePipe.EvaluateForegroundForTest(fakeHwnd, "steam.exe");
            Check(fakeHook3.Installed && fakeHook3.UninstallCount == 0,
                  "pauseHookInGames=false keeps the hook installed (old behavior)", "");
            FeedLetters(noPausePipe, "ghbdtn", "en", fakeHwnd, "steam.exe");
            Check(noPausePipe.CurrentBuffer.Length == 0,
                  "pauseHookInGames=false: game typing is still not buffered", "");

            // gameAutoDetect=false: no game detection => no suspension
            AppConfig noDetectCfg = hookCfg.Clone();
            noDetectCfg.GameAutoDetect = false;
            long hookClock4 = 9400000;
            FakeKeyboardHook fakeHook4 = new FakeKeyboardHook();
            KeyboardPipeline noDetectPipe = new KeyboardPipeline(noDetectCfg,
                new Detector(models, DetectorOptions.FromConfig(noDetectCfg)), new RecordingCorrector(),
                delegate { return hookClock4; }, new GameDetector(noDetectCfg, new FakeWindowProbe()), fakeHook4);
            noDetectPipe.Install();
            hookClock4 += 1000;
            noDetectPipe.EvaluateForegroundForTest(fakeHwnd, "steam.exe");
            Check(fakeHook4.Installed && fakeHook4.UninstallCount == 0,
                  "gameAutoDetect=false: hook is not suspended", "");

            // disabled pipeline: Install() must not install anything
            AppConfig offHookCfg = new AppConfig();
            offHookCfg.Enabled = false;
            FakeKeyboardHook fakeHook5 = new FakeKeyboardHook();
            KeyboardPipeline offHookPipe = new KeyboardPipeline(offHookCfg,
                new Detector(models, DetectorOptions.FromConfig(offHookCfg)), new RecordingCorrector(),
                delegate { return hookClock4; }, new GameDetector(offHookCfg, new FakeWindowProbe()), fakeHook5);
            Check(offHookPipe.Install() && fakeHook5.InstallCount == 0 && !fakeHook5.Installed,
                  "disabled: Install() does not install the hook", "");

            // ---- summary ----
            Console.WriteLine();
            Console.WriteLine("---------------------------------------------------");
            PrintGroups();
            Console.WriteLine("checks=" + _checks + "  failures=" + _failures);
            if (_failures == 0)
            {
                Console.WriteLine("SELFTEST PASSED");
                return 0;
            }
            Console.WriteLine("SELFTEST FAILED");
            return 1;
        }

        // ------------------------------------------------------------------
        //  --tune: reproduce the threshold calibration on the dev corpus
        // ------------------------------------------------------------------
        public static int Tune(string modelPath, string devCorpusPath, string testDataDir)
        {
            Console.WriteLine("KeyFlow threshold tuner");
            Console.WriteLine("=======================");
            ModelSet models = ModelSet.Load(modelPath);
            AppConfig cfg = new AppConfig();
            DetectorOptions options = DetectorOptions.FromConfig(cfg);
            Detector detector = new Detector(models, options);
            List<CorpusRow> dev = LoadCorpus(devCorpusPath);
            List<CorpusRow> test = null;
            string testCorpus = Path.Combine(testDataDir, "corpus_selftest.tsv");
            if (File.Exists(testCorpus)) test = LoadCorpus(testCorpus);
            Console.WriteLine("dev corpus: " + dev.Count + " cases, minLetters=" + options.AutoMinLetters);

            int[] bucketCases = new int[6];
            List<double>[] bucketDiffs = new List<double>[6];
            List<bool>[] bucketWant = new List<bool>[6];
            for (int i = 0; i < 6; i++) { bucketDiffs[i] = new List<double>(); bucketWant[i] = new List<bool>(); }

            for (int i = 0; i < dev.Count; i++)
            {
                CorpusRow row = dev[i];
                Decision d = detector.Decide(row.Typed, row.Layout);
                if (d.Letters == 0 || d.Letters < options.AutoMinLetters) continue;
                if (d.Converted == row.Typed) continue;
                int b = Detector.Bucket(d.Letters);
                bucketDiffs[b].Add(d.Diff);
                bucketWant[b].Add(row.WantConvert);
                bucketCases[b]++;
            }

            double[] tuned = new double[6];
            for (int b = 0; b < 6; b++)
            {
                int bestOk = -1;
                double bestT = 0.0;
                for (int step = 0; step <= 200; step++)
                {
                    double t = step * 0.02;
                    int ok = 0;
                    for (int j = 0; j < bucketDiffs[b].Count; j++)
                    {
                        bool got = bucketDiffs[b][j] < -t;
                        if (got == bucketWant[b][j]) ok++;
                    }
                    // ascending scan + strict '>' keeps the smallest margin that reaches
                    // the best accuracy (identical to tools/model/eval_proto.py)
                    if (ok > bestOk)
                    {
                        bestOk = ok;
                        bestT = t;
                    }
                }
                tuned[b] = Math.Round(bestT, 2);
            }
            Console.WriteLine("bucket sizes (by letter count): <=2:" + bucketCases[0] + " 3:" + bucketCases[1]
                + " 4:" + bucketCases[2] + " 5:" + bucketCases[3] + " 6:" + bucketCases[4] + " 7+:" + bucketCases[5]);
            Console.Write("tuned thresholds: new double[] { ");
            for (int i = 0; i < 6; i++) Console.Write(Inv(tuned[i]) + (i < 5 ? ", " : ""));
            Console.WriteLine(" }");

            DetectorOptions tunedOptions = DetectorOptions.FromConfig(cfg);
            tunedOptions.Thresholds = tuned;
            Detector tunedDetector = new Detector(models, tunedOptions);
            EvalResult devResult = Evaluate(tunedDetector, dev, options.AutoMinLetters, false, 0);
            PrintEval("dev corpus @ tuned thresholds", devResult, dev.Count);
            if (test != null)
            {
                EvalResult testResult = Evaluate(tunedDetector, test, options.AutoMinLetters, true, 12);
                PrintEval("selftest corpus @ tuned thresholds (held out)", testResult, test.Count);
                if (testResult.Failures.Count > 0)
                {
                    Console.WriteLine("  failures (up to 12):");
                    for (int i = 0; i < testResult.Failures.Count; i++) Console.WriteLine("    " + testResult.Failures[i]);
                }
            }
            return 0;
        }

        // ------------------------------------------------------------------
        public static int Decide(string modelPath, string text, string layout)
        {
            ModelSet models = ModelSet.Load(modelPath);
            AppConfig cfg = new AppConfig();
            Detector detector = new Detector(models, DetectorOptions.FromConfig(cfg));
            Decision d = detector.Decide(text, layout);
            Console.WriteLine("layout=" + layout + " typed=\"" + text + "\" letters=" + d.Letters);
            Console.WriteLine("converted=\"" + (d.Converted == null ? "" : d.Converted) + "\"");
            Console.WriteLine("score(typed)=" + Inv(d.ScoreTyped) + " score(converted)=" + Inv(d.ScoreOther) + " diff=" + Inv(d.Diff));
            Console.WriteLine("margin=" + Inv(Detector.ThresholdFor(cfg.Thresholds, d.Letters))
                + " decision=" + (d.Convert ? "CONVERT" : "KEEP") + " reason=" + d.Reason);
            return 0;
        }

        // ------------------------------------------------------------------
        //  helpers
        // ------------------------------------------------------------------
        // ---- pipeline test helpers (no hook, no SendInput) ----
        private static void FeedLetters(KeyboardPipeline pipeline, string enLetters, string layout, IntPtr hwnd, string proc)
        {
            for (int i = 0; i < enLetters.Length; i++)
            {
                int vk = (int)char.ToUpperInvariant(enLetters[i]);
                pipeline.HandleKeyDown(vk, false, false, layout, hwnd, false, proc);
            }
        }

        private static void PressVk(KeyboardPipeline pipeline, int vk, bool shift, string layout, IntPtr hwnd, string proc)
        {
            pipeline.HandleKeyDown(vk, shift, false, layout, hwnd, false, proc);
        }

        private static void CheckPlan(RecordingCorrector recorder, int index, int backspaces, string text, string targetLayout, string name)
        {
            bool exists = recorder.Retypes.Count > index;
            string got = exists ? recorder.Retypes[index] : "(no correction)";
            string expected = backspaces + "|" + text + "|" + targetLayout;
            Check(exists && got == expected, name, "expected " + Show(expected) + " got " + Show(got));
        }

        private static void CheckPlanOrder(RecordingCorrector recorder, int index, int backspaces, string text,
                                           string targetLayout, string name)
        {
            bool exists = recorder.Plans.Count > index;
            string got = exists ? recorder.Plans[index] : "(no correction)";
            string expected = "backspace(" + backspaces + ") -> layout(" + targetLayout + ") -> unicode(\"" + text + "\")";
            Check(exists && got == expected, name, "expected " + Show(expected) + " got " + Show(got));
        }

        private static void DoubleShiftTap(KeyboardPipeline pipeline, IntPtr hwnd, string proc, long t)
        {
            pipeline.HandleKeyDown(Native.VK_LSHIFT, false, false, "en", hwnd, false, proc, false, t);
            pipeline.HandleKeyUp(Native.VK_LSHIFT, t + 10);
            pipeline.HandleKeyDown(Native.VK_LSHIFT, false, false, "en", hwnd, false, proc, false, t + 20);
            pipeline.HandleKeyUp(Native.VK_LSHIFT, t + 20);
        }

        private static void MakeTerminatedSegment(KeyboardPipeline pipeline, IntPtr hwnd, long clock)
        {
            FeedLetters(pipeline, "ghbdtn", "en", hwnd, null);
            PressVk(pipeline, Native.VK_SPACE, false, "en", hwnd, null);
        }

        private static void Check(bool condition, string name, string detail)
        {
            _checks++;
            if (condition) return;
            _failures++;
            Console.WriteLine("  FAIL " + name + (string.IsNullOrEmpty(detail) ? "" : "  [" + detail + "]"));
        }

        private static void CheckEq(string actual, string expected, string name)
        {
            Check(actual == expected, name, actual == expected ? "" : "expected " + Show(expected) + " got " + Show(actual));
        }

        private static string Show(string s)
        {
            if (s == null) return "(null)";
            return "\"" + s + "\"";
        }

        private static string Show(char c)
        {
            if (c == '\0') return "NUL";
            return "\"" + c + "\" (U+" + ((int)c).ToString("X4") + ")";
        }

        private static string Inv(double d)
        {
            return d.ToString("0.00", CultureInfo.InvariantCulture);
        }

        private static string Pct(double v)
        {
            return (v * 100.0).ToString("0.0", CultureInfo.InvariantCulture) + "%";
        }

        private static int NonZero(uint[] values)
        {
            int n = 0;
            for (int i = 0; i < values.Length; i++) if (values[i] != 0) n++;
            return n;
        }

        private static List<CorpusRow> LoadCorpus(string path)
        {
            List<CorpusRow> rows = new List<CorpusRow>();
            string[] lines = File.ReadAllLines(path, Encoding.UTF8);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line == null) continue;
                if (line.Trim().Length == 0) continue;
                string[] f = line.Split('\t');
                if (f.Length < 6) continue;
                if (f[0] == "id") continue;
                CorpusRow r = new CorpusRow();
                r.Id = f[0];
                r.Category = f[1];
                r.Layout = f[2];
                r.Typed = f[3];
                r.Label = f[4];
                r.Expected = f[5];
                r.Note = f.Length > 6 ? f[6] : "";
                rows.Add(r);
            }
            return rows;
        }

        private static EvalResult Evaluate(Detector detector, List<CorpusRow> rows, int minLetters, bool collectFailures, int maxFailures)
        {
            EvalResult r = new EvalResult();
            for (int i = 0; i < rows.Count; i++)
            {
                CorpusRow row = rows[i];
                Decision d = detector.Decide(row.Typed, row.Layout);
                bool predicted = d.Convert;
                bool want = row.WantConvert;
                bool textOk = !predicted || d.Converted == row.Expected;
                if (!textOk) r.TextMismatches++;
                if (want && predicted) r.TP++;
                else if (want && !predicted) r.FN++;
                else if (!want && predicted) r.FP++;
                else r.TN++;
                int[] cat;
                if (!r.ByCategory.TryGetValue(row.Category, out cat)) { cat = new int[2]; r.ByCategory[row.Category] = cat; }
                cat[0]++;
                bool correct = predicted == want && textOk;
                if (correct) cat[1]++;
                if (!correct && collectFailures && r.Failures.Count < maxFailures)
                {
                    r.Failures.Add(row.Category + " layout=" + row.Layout + " typed=" + Show(row.Typed)
                        + " want=" + row.Label + " got=" + (predicted ? "convert" : "keep")
                        + " diff=" + Inv(d.Diff) + " letters=" + d.Letters
                        + " converted=" + Show(d.Converted) + " expected=" + Show(row.Expected)
                        + " reason=" + d.Reason);
                }
            }
            r.Total = rows.Count;
            int correctCount = r.TP + r.TN;
            r.Accuracy = r.Total == 0 ? 0 : correctCount / (double)r.Total;
            r.Precision = (r.TP + r.FP) == 0 ? 0 : r.TP / (double)(r.TP + r.FP);
            r.Recall = (r.TP + r.FN) == 0 ? 0 : r.TP / (double)(r.TP + r.FN);
            r.F1 = (r.Precision + r.Recall) == 0 ? 0 : 2.0 * r.Precision * r.Recall / (r.Precision + r.Recall);
            return r;
        }

        private static void PrintEval(string label, EvalResult r, int total)
        {
            Console.WriteLine("  " + label + ": cases=" + total
                + "  accuracy=" + Pct(r.Accuracy) + "  precision=" + Pct(r.Precision)
                + "  recall=" + Pct(r.Recall) + "  f1=" + Pct(r.F1));
            Console.WriteLine("    tp=" + r.TP + " fp=" + r.FP + " fn=" + r.FN + " tn=" + r.TN
                + " textMismatches=" + r.TextMismatches);
            List<string> cats = new List<string>(r.ByCategory.Keys);
            cats.Sort(StringComparer.Ordinal);
            for (int i = 0; i < cats.Count; i++)
            {
                int[] cat = r.ByCategory[cats[i]];
                Console.WriteLine("      " + cats[i].PadRight(22) + cat[1].ToString().PadLeft(4) + "/"
                    + cat[0].ToString().PadRight(4) + " " + Pct(cat[0] == 0 ? 0 : cat[1] / (double)cat[0]));
            }
        }

        private static int CountOov(List<CorpusRow> rows, ModelSet models)
        {
            int oov = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                CorpusRow row = rows[i];
                string layout = row.WantConvert ? LayoutMap.Other(row.Layout) : row.Layout;
                LangModel m = models.Get(layout);
                if (m == null) { oov++; continue; }
                List<string> runs = LayoutMap.LetterRuns(row.Expected, layout);
                bool anyOov = false;
                for (int j = 0; j < runs.Count; j++)
                {
                    if (!m.WordLog10.ContainsKey(runs[j].ToLowerInvariant())) { anyOov = true; break; }
                }
                if (anyOov || runs.Count == 0) oov++;
            }
            return oov;
        }
    }
}
