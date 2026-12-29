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
        /// <summary>v0.12: substitution plans ("backspaces|text|cursorBack").</summary>
        public readonly List<string> Substitutes = new List<string>();
        /// <summary>v0.12: readable substitution plan order for assertions.</summary>
        public readonly List<string> SubstitutePlans = new List<string>();
        public string LastSelectionError;

        public void Retype(int backspaces, string text, string targetLayout)
        {
            Retypes.Add(backspaces + "|" + text + "|" + targetLayout);
            Plans.Add("backspace(" + backspaces + ") -> layout(" + targetLayout + ") -> unicode(\"" + text + "\")");
        }

        public void Substitute(int backspaces, string text, int cursorBack)
        {
            Substitutes.Add(backspaces + "|" + text + "|" + cursorBack);
            SubstitutePlans.Add("backspace(" + backspaces + ") -> unicode(\"" + text + "\") -> left(" + cursorBack + ")");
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

    /// <summary>Test double for IContextProbe (v0.9): describes only the windows registered
    /// here. The real UI Automation is never called from --selftest.</summary>
    internal sealed class FakeContextProbe : IContextProbe
    {
        private readonly Dictionary<IntPtr, ContextInfo> _infos = new Dictionary<IntPtr, ContextInfo>();
        public int Calls;

        public void Set(IntPtr hwnd, bool available, bool isPassword, bool isEditable,
                        string controlTypeName, string frameworkId)
        {
            ContextInfo info = new ContextInfo();
            info.Available = available;
            info.IsPassword = isPassword;
            info.IsEditable = isEditable;
            info.ControlTypeName = controlTypeName;
            info.FrameworkId = frameworkId;
            info.Reason = "fake";
            _infos[hwnd] = info;
        }

        public ContextInfo Get(IntPtr hwnd)
        {
            Calls++;
            ContextInfo info;
            if (_infos.TryGetValue(hwnd, out info)) return info.Clone();
            return ContextInfo.Unavailable("fake: unknown window");
        }
    }

    /// <summary>v0.15: fake probe that records whether the pipeline disposed it (UIA thread).</summary>
    internal sealed class DisposableFakeContextProbe : IContextProbe, IDisposable
    {
        public bool Disposed;
        public ContextInfo Get(IntPtr hwnd) { return ContextInfo.Unavailable("disposable fake"); }
        public void Dispose() { Disposed = true; }
    }

    /// <summary>Test double for ISelectionAccessor (v0.12): no clipboard, no input; records
    /// what the pipeline read and wrote so the case-cycle action can be asserted.</summary>
    internal sealed class FakeSelectionAccessor : ISelectionAccessor
    {
        public string Selection;
        public string Written;
        public string ReadError = null;
        public bool WriteResult = true;
        public int Reads;
        public int Writes;

        public FakeSelectionAccessor(string selection)
        {
            Selection = selection;
        }

        public string Read(out string error)
        {
            Reads++;
            error = ReadError;
            return Selection;
        }

        public bool Write(string text, out string error)
        {
            Writes++;
            Written = text;
            Selection = text;
            error = null;
            return WriteResult;
        }
    }

    /// <summary>v0.15.1: fake clipboard model with text + a non-text ("image") payload.
    /// SetText and Ctrl+C replace everything; Capture/Restore snapshot and put back BOTH
    /// formats.  The real clipboard is never touched.</summary>
    internal sealed class FakeSelectionClipboard
    {
        public const string ImageFormat = "KeyFlowSelftest.Image";
        public string Text;
        public string Image;
        public int Sequence = 100;
        public int Captures;
        public int Restores;
        public string SelectionToCopy;
        public bool Pasted;
        public string PastedText;

        public FakeSelectionClipboard(string text, string image)
        {
            Text = text;
            Image = image;
        }

        public ClipboardBackup Capture()
        {
            Captures++;
            ClipboardBackup backup = new ClipboardBackup();
            backup.WasEmpty = Text == null && Image == null;
            if (!backup.WasEmpty)
            {
                DataObject data = new DataObject();
                if (Text != null) data.SetData(DataFormats.UnicodeText, false, Text);
                if (Image != null) data.SetData(ImageFormat, false, Image);
                backup.Data = data;
            }
            return backup;
        }

        public bool Restore(ClipboardBackup backup)
        {
            Restores++;
            if (backup == null) return false;
            if (backup.WasEmpty || backup.Data == null)
            {
                Text = null;
                Image = null;
                return true;
            }
            Text = backup.Data.GetDataPresent(DataFormats.UnicodeText, false)
                ? backup.Data.GetData(DataFormats.UnicodeText, false) as string : null;
            Image = backup.Data.GetDataPresent(ImageFormat, false)
                ? backup.Data.GetData(ImageFormat, false) as string : null;
            return true;
        }

        public string GetText() { return Text; }

        public bool SetText(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            Text = text;
            Image = null;
            return true;
        }

        public uint GetSequence() { return (uint)Sequence; }

        public void CopyChord()
        {
            Text = SelectionToCopy;
            Image = null;
            Sequence++;
        }

        public void PasteChord()
        {
            Pasted = true;
            PastedText = Text;
        }

        public void Sleep(int ms) { }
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
            // v0.15: Other(layout) now consults the installed layouts; pin the classic
            // EN+RU pair so the whole selftest is deterministic on any machine.
            LayoutMap.SetInstalledLayoutsForTest(new string[] { LayoutMap.En, LayoutMap.Ru });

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

            // ---- [1/18] layout conversion fixtures ----
            Console.WriteLine();
            Console.WriteLine("[1/18] layout conversion (EN <-> RU <-> UK)");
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

            // ---- [2/18] virtual-key translation ----
            Console.WriteLine();
            Console.WriteLine("[2/18] virtual-key -> character translation");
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

            // ---- [3/18] detector on the labeled corpus ----
            Console.WriteLine();
            Console.WriteLine("[3/18] detector on labeled corpus (held-out word forms)");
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

            // ---- [4/18] dev corpus sanity ----
            Console.WriteLine();
            Console.WriteLine("[4/18] dev corpus (used for threshold tuning; informational)");
            Mark("dev corpus");
            string devCorpus = Path.Combine(testDataDir, "corpus_dev.tsv");
            if (File.Exists(devCorpus))
            {
                List<CorpusRow> devRows = LoadCorpus(devCorpus);
                EvalResult devResult = Evaluate(detector, devRows, options.AutoMinLetters, false, 0);
                PrintEval("dev corpus", devResult, devRows.Count);
            }
            else Check(false, "testdata/corpus_dev.tsv exists", devCorpus);

            // ---- [5/18] config save/load roundtrip ----
            Console.WriteLine();
            Console.WriteLine("[5/18] config save/load roundtrip");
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
                c.HotkeyAddWord = "Alt+Shift+3";
                c.FixStuckShift = false;
                c.AllowHotkeysInMonitor = true;
                c.ExcludedProcesses.Add("notepad.exe");
                c.ExcludedProcesses.Add("cmd.exe");
                c.Autostart = true;
                c.LogDecisions = false;
                c.RedactText = false;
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
                c.UiaEnabled = false;
                c.UiaGating = AppConfig.UiaGatingFull;
                c.UiaTimeoutMs = 120;
                c.HotkeyCycleCase = "Alt+Shift+4";
                c.SubstitutionsEnabled = false;
                c.SubstitutionMarker = "^";
                c.SubstitutionRules.Add(new SubstitutionRule("\u0430\u0434\u0440\u0435\u0441",
                    "\u041c\u043e\u0441\u043a\u0432\u0430|, \u0443\u043b. \u041b\u0435\u043d\u0438\u043d\u0430", true));
                c.SubstitutionRules.Add(new SubstitutionRule("sig", "line1\nline2", false));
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
                Check(l.RedactText == c.RedactText && !l.RedactText, "config.redactText roundtrip (schema v11)", "");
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
                Check(!l.UiaEnabled && l.UiaGating == AppConfig.UiaGatingFull && l.UiaTimeoutMs == 120,
                      "config UIA keys roundtrip (schema v7)",
                      "enabled=" + l.UiaEnabled + " gating=" + l.UiaGating + " timeout=" + l.UiaTimeoutMs);
                Check(l.HotkeyAddWord == "Alt+Shift+3" && !l.FixStuckShift,
                      "config v9 keys roundtrip (hotkeyAddWord, fixStuckShift)",
                      "hotkey=" + l.HotkeyAddWord + " fix=" + l.FixStuckShift);
                Check(l.HotkeyCycleCase == "Alt+Shift+4" && !l.SubstitutionsEnabled
                      && l.SubstitutionMarker == "^" && l.SubstitutionRules.Count == 2
                      && l.SubstitutionRules[0].Trigger == "\u0430\u0434\u0440\u0435\u0441"
                      && l.SubstitutionRules[0].Replacement == "\u041c\u043e\u0441\u043a\u0432\u0430|, \u0443\u043b. \u041b\u0435\u043d\u0438\u043d\u0430"
                      && l.SubstitutionRules[0].Enabled
                      && l.SubstitutionRules[1].Trigger == "sig"
                      && l.SubstitutionRules[1].Replacement == "line1\nline2"
                      && !l.SubstitutionRules[1].Enabled,
                      "config v10 keys roundtrip (hotkeyCycleCase, substitutions, marker)",
                      "hotkey=" + l.HotkeyCycleCase + " rules=" + l.SubstitutionRules.Count
                      + " marker=" + l.SubstitutionMarker);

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

                // v7 -> v8: single letters become convertible; only the old default is raised
                string v7Default = Path.Combine(tempDir, "config-v7-default.json");
                File.WriteAllText(v7Default,
                    "{\"version\":7,\"enabled\":true,\"mode\":\"active\",\"autoMinLetters\":2}",
                    new UTF8Encoding(false));
                AppConfig v8a = AppConfig.Load(v7Default);
                Check(v8a.Version == AppConfig.SchemaVersion && v8a.WasMigrated && v8a.AutoMinLetters == 1,
                      "config v7->v8 migration lowers autoMinLetters 2 -> 1", "min=" + v8a.AutoMinLetters);
                string v7CustomMin = Path.Combine(tempDir, "config-v7-custom-min.json");
                File.WriteAllText(v7CustomMin,
                    "{\"version\":7,\"enabled\":true,\"mode\":\"active\",\"autoMinLetters\":3}",
                    new UTF8Encoding(false));
                AppConfig v8b = AppConfig.Load(v7CustomMin);
                Check(v8b.AutoMinLetters == 3, "config v7->v8 migration keeps a custom autoMinLetters",
                      "min=" + v8b.AutoMinLetters);

                // v8 -> v9: only the two new keys are added, every v8 setting is preserved
                string v8ToV9Path = Path.Combine(tempDir, "config-v8-to-v9.json");
                File.WriteAllText(v8ToV9Path,
                    "{\"version\":8,\"enabled\":true,\"mode\":\"active\",\"autoMinLetters\":3,"
                    + "\"userWords\":[\"kuen\"],\"uiaGating\":\"full\",\"learningEnabled\":false}",
                    new UTF8Encoding(false));
                AppConfig migratedV8 = AppConfig.Load(v8ToV9Path);
                Check(migratedV8.Version == AppConfig.SchemaVersion && migratedV8.WasMigrated,
                      "config v8 -> v9 migration bumps the schema and flags a re-save",
                      "version=" + migratedV8.Version);
                Check(migratedV8.FixStuckShift && migratedV8.HotkeyAddWord == "Ctrl+Shift+3",
                      "config v8 -> v9 migration adds fixStuckShift=true and hotkeyAddWord=Ctrl+Shift+3",
                      "fix=" + migratedV8.FixStuckShift + " hotkey=" + migratedV8.HotkeyAddWord);
                Check(migratedV8.AutoMinLetters == 3 && migratedV8.UiaGating == AppConfig.UiaGatingFull
                      && migratedV8.UserWords.Count == 1 && !migratedV8.LearningEnabled,
                      "config v8 -> v9 migration preserves every v8 setting", "");
                string v9Path = Path.Combine(tempDir, "config-v9.json");
                migratedV8.Save(v9Path);
                string v9Text = File.ReadAllText(v9Path, Encoding.UTF8);
                Check(v9Text.Contains("\"version\": " + AppConfig.SchemaVersion)
                      && v9Text.Contains("\"fixStuckShift\"") && v9Text.Contains("\"hotkeyAddWord\""),
                      "config v9 writes version/fixStuckShift/hotkeyAddWord", "");
                AppConfig reloadedV9 = AppConfig.Load(v9Path);
                Check(!reloadedV9.WasMigrated && reloadedV9.HotkeyAddWord == "Ctrl+Shift+3"
                      && reloadedV9.FixStuckShift,
                      "config v9 reload keeps the keys and does not migrate again", "");

                // v9 -> v10: only the v0.12 keys are added, every v9 setting is preserved
                string v9ToV10Path = Path.Combine(tempDir, "config-v9-to-v10.json");
                File.WriteAllText(v9ToV10Path,
                    "{\"version\":9,\"enabled\":true,\"mode\":\"active\",\"autoMinLetters\":3,"
                    + "\"userWords\":[\"kuen\"],\"uiaGating\":\"full\",\"learningEnabled\":false,"
                    + "\"hotkeyAddWord\":\"Alt+Shift+3\",\"fixStuckShift\":false}",
                    new UTF8Encoding(false));
                AppConfig migratedV9 = AppConfig.Load(v9ToV10Path);
                Check(migratedV9.Version == AppConfig.SchemaVersion && migratedV9.WasMigrated,
                      "config v9 -> v10 migration bumps the schema and flags a re-save",
                      "version=" + migratedV9.Version);
                Check(migratedV9.HotkeyCycleCase == "Ctrl+Shift+4" && migratedV9.SubstitutionsEnabled
                      && migratedV9.SubstitutionMarker == "|" && migratedV9.SubstitutionRules.Count == 0,
                      "config v9 -> v10 migration adds the v0.12 defaults (hotkey/marker/rules)",
                      "hotkey=" + migratedV9.HotkeyCycleCase + " marker=" + migratedV9.SubstitutionMarker);
                Check(migratedV9.AutoMinLetters == 3 && migratedV9.UiaGating == AppConfig.UiaGatingFull
                      && migratedV9.UserWords.Count == 1 && !migratedV9.LearningEnabled
                      && migratedV9.HotkeyAddWord == "Alt+Shift+3" && !migratedV9.FixStuckShift,
                      "config v9 -> v10 migration preserves every v9 setting", "");
                string v10Path = Path.Combine(tempDir, "config-v10.json");
                migratedV9.SubstitutionRules.Add(new SubstitutionRule("addr", "Moscow", true));
                migratedV9.SubstitutionMarker = "~";
                migratedV9.Save(v10Path);
                string v10Text = File.ReadAllText(v10Path, Encoding.UTF8);
                Check(v10Text.Contains("\"version\": " + AppConfig.SchemaVersion)
                      && v10Text.Contains("\"hotkeyCycleCase\"") && v10Text.Contains("\"substitutionsEnabled\"")
                      && v10Text.Contains("\"substitutions\"") && v10Text.Contains("\"substitutionMarker\""),
                      "config v10 writes version/hotkeyCycleCase/substitutions/marker", "");
                AppConfig reloadedV10 = AppConfig.Load(v10Path);
                Check(!reloadedV10.WasMigrated && reloadedV10.HotkeyCycleCase == "Ctrl+Shift+4"
                      && reloadedV10.SubstitutionMarker == "~" && reloadedV10.SubstitutionRules.Count == 1
                      && reloadedV10.SubstitutionRules[0].Trigger == "addr",
                      "config v10 reload keeps the keys/rules and does not migrate again", "");

                AppConfig defaultsCfg = new AppConfig();
                uint defMods, defVk;
                Check(defaultsCfg.HotkeyLastWord == "Ctrl+Shift+1" && defaultsCfg.HotkeySelection == "Ctrl+Shift+2",
                      "default hotkeys are Ctrl+Shift+1 / Ctrl+Shift+2", "");
                Check(defaultsCfg.HotkeyAddWord == "Ctrl+Shift+3" && defaultsCfg.FixStuckShift,
                      "defaults: hotkeyAddWord=Ctrl+Shift+3 and fixStuckShift=true (v0.11)",
                      "hotkey=" + defaultsCfg.HotkeyAddWord + " fix=" + defaultsCfg.FixStuckShift);
                Check(HotkeyWindow.ParseHotkey(defaultsCfg.HotkeyAddWord, out defMods, out defVk),
                      "default add-word hotkey parses", defaultsCfg.HotkeyAddWord);
                Check(defaultsCfg.HotkeyCycleCase == "Ctrl+Shift+4" && defaultsCfg.SubstitutionsEnabled
                      && defaultsCfg.SubstitutionMarker == "|" && defaultsCfg.SubstitutionRules.Count == 0,
                      "defaults: hotkeyCycleCase=Ctrl+Shift+4, substitutions on, empty rules, marker | (v0.12)",
                      "hotkey=" + defaultsCfg.HotkeyCycleCase + " marker=" + defaultsCfg.SubstitutionMarker);
                Check(HotkeyWindow.ParseHotkey(defaultsCfg.HotkeyCycleCase, out defMods, out defVk),
                      "default cycle-case hotkey parses", defaultsCfg.HotkeyCycleCase);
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

                AppConfig badUia = new AppConfig();
                badUia.UiaGating = " WEIRD ";
                badUia.UiaTimeoutMs = 1;
                badUia.Normalize();
                Check(badUia.UiaGating == AppConfig.UiaGatingPassword
                      && badUia.UiaTimeoutMs == Win32UiaContextProbe.MinTimeoutMs,
                      "config: unknown uiaGating falls back to password, UIA timeout clamped at the bottom",
                      "gating=" + badUia.UiaGating + " timeout=" + badUia.UiaTimeoutMs);
                AppConfig bigUia = new AppConfig();
                bigUia.UiaGating = "OFF";
                bigUia.UiaTimeoutMs = 5000;
                bigUia.Normalize();
                Check(bigUia.UiaGating == AppConfig.UiaGatingOff
                      && bigUia.UiaTimeoutMs == Win32UiaContextProbe.MaxTimeoutMs,
                      "config: uiaGating is lowercased, UIA timeout clamped at the top",
                      "gating=" + bigUia.UiaGating + " timeout=" + bigUia.UiaTimeoutMs);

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
                            if (lbl != null && lbl.Text != null && lbl.Text.Contains(AppInfo.Version)) titleOk = true;
                        }
                        Check(form.Result.UserWords.Count == 1 && form.Result.LearnedWords.Count == 1 && titleOk,
                              "settings dialog exposes userWords/learnedWords and the current AppInfo.Version title", form.Text);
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

            // ---- [6/18] user dictionary, learning and short words (v0.8) ----
            Console.WriteLine();
            Console.WriteLine("[6/18] user dictionary, learning and short words (v0.8, simulated events)");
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
                Logger.Flush(); // v0.15: the log is written by a background thread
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

                // (f2) v0.12.1: 1-2 letter "words" are never auto-learned (test noise guard)
                learnClock += 500;
                FeedLetters(pipeLearn, "bs", "ru", fakeHwnd, null);
                PressVk(pipeLearn, Native.VK_SPACE, false, "ru", fakeHwnd, null);
                CheckPlan(recLearn, 3, 2, "bs", "en", "learning guard: a 2-letter word was auto-converted");
                learnClock += 500;
                DoubleShiftTap(pipeLearn, fakeHwnd, null, learnClock);
                Check(learnCfg.LearnedWords.Count == 1,
                      "learning guard: a 2-letter word is not added to learnedWords",
                      "learned=" + learnCfg.LearnedWords.Count);
                Logger.Flush(); // v0.15: the log is written by a background thread
                string guardLog = File.Exists(dictLog) ? File.ReadAllText(dictLog, Encoding.UTF8) : "";
                Check(guardLog.Contains("learn skipped"),
                      "learning guard: the skip is explained in the log", "");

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

                // (k2) config schema v7: UIA context keys and the v6 -> v7 migration
                string v6ToV7Path = Path.Combine(dictTempDir, "config-v6-to-v7.json");
                File.WriteAllText(v6ToV7Path,
                    "{\"version\":6,\"enabled\":true,\"mode\":\"active\",\"autoMinLetters\":3,"
                    + "\"doubleShiftWindowMs\":350,\"learningEnabled\":false,"
                    + "\"userWords\":[\"kuen\"],\"learnedWords\":[\"ghbdtn\"]}",
                    new UTF8Encoding(false));
                AppConfig migratedV6ToV7 = AppConfig.Load(v6ToV7Path);
                Check(migratedV6ToV7.Version == AppConfig.SchemaVersion && migratedV6ToV7.WasMigrated,
                      "config v6 -> v7 migration bumps the schema and flags a re-save",
                      "version=" + migratedV6ToV7.Version);
                Check(migratedV6ToV7.AutoMinLetters == 3,
                      "config v6 migration keeps an explicit autoMinLetters=3", "min=" + migratedV6ToV7.AutoMinLetters);
                Check(migratedV6ToV7.UiaEnabled && migratedV6ToV7.UiaGating == AppConfig.UiaGatingPassword
                      && migratedV6ToV7.UiaTimeoutMs == AppConfig.DefaultUiaTimeoutMs,
                      "config v6 -> v7 migration adds safe UIA defaults (enabled/password/80)",
                      "enabled=" + migratedV6ToV7.UiaEnabled + " gating=" + migratedV6ToV7.UiaGating
                      + " timeout=" + migratedV6ToV7.UiaTimeoutMs);
                Check(migratedV6ToV7.UserWords.Count == 1 && migratedV6ToV7.LearnedWords.Count == 1
                      && !migratedV6ToV7.LearningEnabled && migratedV6ToV7.DoubleShiftWindowMs == 350,
                      "config v6 -> v7 migration preserves the v6 settings", "");
                migratedV6ToV7.UiaGating = AppConfig.UiaGatingFull;
                migratedV6ToV7.UiaTimeoutMs = 120;
                string v7Path = Path.Combine(dictTempDir, "config-v7.json");
                migratedV6ToV7.Save(v7Path);
                string v7Text = File.ReadAllText(v7Path, Encoding.UTF8);
                Check(v7Text.Contains("\"version\": " + AppConfig.SchemaVersion)
                      && v7Text.Contains("\"uiaEnabled\"") && v7Text.Contains("\"uiaGating\"")
                      && v7Text.Contains("\"uiaTimeoutMs\""),
                      "config v7 writes version/uiaEnabled/uiaGating/uiaTimeoutMs", "");
                AppConfig reloadedV7 = AppConfig.Load(v7Path);
                Check(!reloadedV7.WasMigrated && reloadedV7.UiaGating == AppConfig.UiaGatingFull
                      && reloadedV7.UiaTimeoutMs == 120,
                      "config v7 reload keeps the UIA keys and does not migrate again",
                      "migrated=" + reloadedV7.WasMigrated + " gating=" + reloadedV7.UiaGating);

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
                            if (lbl != null && lbl.Text != null && lbl.Text.Contains(AppInfo.Version)) title2Ok = true;
                        }
                        Check(title2Ok, "settings dialog: version title matches AppInfo.Version", form2.Text);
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
                        System.Reflection.FieldInfo fiUia = typeof(SettingsForm).GetField("_chkUia",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        System.Reflection.FieldInfo fiGating = typeof(SettingsForm).GetField("_cmbUiaGating",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        System.Reflection.FieldInfo fiUiaTimeout = typeof(SettingsForm).GetField("_numUiaTimeout",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        Check(fiUia != null && fiGating != null && fiUiaTimeout != null,
                              "settings dialog: UIA context controls exist", "");
                        ((System.Windows.Forms.CheckBox)fiUia.GetValue(form2)).Checked = true;
                        ((System.Windows.Forms.ComboBox)fiGating.GetValue(form2)).SelectedIndex = 1;
                        ((System.Windows.Forms.NumericUpDown)fiUiaTimeout.GetValue(form2)).Value = 120;
                        // v0.11: stuck-Shift checkbox and add-word hotkey
                        System.Reflection.FieldInfo fiStuck = typeof(SettingsForm).GetField("_chkFixStuckShift",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        System.Reflection.FieldInfo fiAddHotkey = typeof(SettingsForm).GetField("_txtHotkeyAddWord",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        Check(fiStuck != null && fiAddHotkey != null,
                              "settings dialog: stuck-Shift checkbox and add-word hotkey exist", "");
                        ((System.Windows.Forms.CheckBox)fiStuck.GetValue(form2)).Checked = false;
                        ((System.Windows.Forms.TextBox)fiAddHotkey.GetValue(form2)).Text = "Alt+Shift+A";
                        // v0.12: cycle-case hotkey and substitution controls
                        System.Reflection.FieldInfo fiCycleHotkey = typeof(SettingsForm).GetField("_txtHotkeyCycleCase",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        System.Reflection.FieldInfo fiSubstEnabled = typeof(SettingsForm).GetField("_chkSubstitutions",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        System.Reflection.FieldInfo fiSubstText = typeof(SettingsForm).GetField("_txtSubstitutions",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        System.Reflection.FieldInfo fiSubstMarker = typeof(SettingsForm).GetField("_txtSubstMarker",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        Check(fiCycleHotkey != null && fiSubstEnabled != null && fiSubstText != null
                              && fiSubstMarker != null,
                              "settings dialog: cycle-case hotkey and substitution controls exist", "");
                        ((System.Windows.Forms.TextBox)fiCycleHotkey.GetValue(form2)).Text = "Alt+Shift+4";
                        ((System.Windows.Forms.CheckBox)fiSubstEnabled.GetValue(form2)).Checked = false;
                        ((System.Windows.Forms.TextBox)fiSubstMarker.GetValue(form2)).Text = "~";
                        ((System.Windows.Forms.TextBox)fiSubstText.GetValue(form2)).Text = "addr = Moscow\r\n!bad = x";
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
                        Check(form2.Result.UiaEnabled && form2.Result.UiaGating == AppConfig.UiaGatingFull
                              && form2.Result.UiaTimeoutMs == 120,
                              "settings dialog: UIA gating/timeout saved from the controls",
                              "enabled=" + form2.Result.UiaEnabled + " gating=" + form2.Result.UiaGating
                              + " timeout=" + form2.Result.UiaTimeoutMs);
                        Check(!form2.Result.FixStuckShift && form2.Result.HotkeyAddWord == "Alt+Shift+A",
                              "settings dialog: fixStuckShift and hotkeyAddWord saved from the controls (v0.11)",
                              "fix=" + form2.Result.FixStuckShift + " hotkey=" + form2.Result.HotkeyAddWord);
                        Check(!form2.Result.SubstitutionsEnabled && form2.Result.HotkeyCycleCase == "Alt+Shift+4"
                              && form2.Result.SubstitutionMarker == "~"
                              && form2.Result.SubstitutionRules.Count == 2
                              && form2.Result.SubstitutionRules[0].Trigger == "addr"
                              && form2.Result.SubstitutionRules[0].Replacement == "Moscow"
                              && form2.Result.SubstitutionRules[0].Enabled
                              && form2.Result.SubstitutionRules[1].Trigger == "bad"
                              && !form2.Result.SubstitutionRules[1].Enabled,
                              "settings dialog: cycle-case hotkey and substitutions saved from the controls (v0.12)",
                              "hotkey=" + form2.Result.HotkeyCycleCase + " rules=" + form2.Result.SubstitutionRules.Count
                              + " marker=" + form2.Result.SubstitutionMarker);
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

            // ---- [7/18] word forms in the dictionary: Snowball/Porter stemmer (v0.11) ----
            Console.WriteLine();
            Console.WriteLine("[7/18] dictionary word forms: Snowball RU + Porter EN stems (v0.11, pure modules)");
            Mark("word forms + stemmer");

            // (a) the Russian Snowball stemmer against 120 OFFICIAL word/stem pairs
            string stemFixture = Path.Combine(testDataDir, "stemmer_ru.tsv");
            if (!File.Exists(stemFixture))
            {
                Check(false, "testdata/stemmer_ru.tsv exists", stemFixture);
            }
            else
            {
                string[] stemLines = File.ReadAllLines(stemFixture, Encoding.UTF8);
                int stemPairs = 0;
                int stemBad = 0;
                string firstStemFailure = null;
                for (int i = 0; i < stemLines.Length; i++)
                {
                    string line = stemLines[i];
                    if (line == null) continue;
                    line = line.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;
                    string[] f = line.Split('\t');
                    if (f.Length < 2) continue;
                    stemPairs++;
                    string got = Stemmer.Russian(f[0]);
                    if (got != f[1])
                    {
                        stemBad++;
                        if (firstStemFailure == null)
                            firstStemFailure = f[0] + ": expected " + Show(f[1]) + " got " + Show(got);
                    }
                }
                Check(stemPairs >= 100, "stemmer: >= 100 official Snowball sample pairs in testdata/stemmer_ru.tsv",
                      "pairs=" + stemPairs);
                Check(stemBad == 0, "stemmer: Russian Snowball matches every official sample pair",
                      "mismatches=" + stemBad + (firstStemFailure == null ? "" : " first=" + firstStemFailure));
            }

            // (b) Snowball rule cases and the stemmer routing
            CheckEq(Stemmer.Normalize("\u0401\u043B\u043A\u0430"), "\u0435\u043B\u043A\u0430", "stemmer: normalization is lowercase + yo -> ye");
            CheckEq(Stemmer.Stem("\u0418\u0432\u0430\u043D"), "\u0438\u0432\u0430", "stemmer: Snowball drops the short-participle -n of \"\u0418\u0432\u0430\u043D\"");
            CheckEq(Stemmer.Stem("\u0418\u0432\u0430\u043D\u0430"), "\u0438\u0432\u0430", "stemmer: \"\u0418\u0432\u0430\u043D\u0430\" has the same stem as \"\u0418\u0432\u0430\u043D\"");
            CheckEq(Stemmer.Stem("\u0418\u0432\u0430\u043D\u0443"), "\u0438\u0432\u0430\u043D", "stemmer: \"\u0418\u0432\u0430\u043D\u0443\" stems to \"\u0438\u0432\u0430\u043D\" (one-letter prefix case)");
            CheckEq(Stemmer.Stem("\u0418\u0432\u0430\u043D\u043E\u043C"), "\u0438\u0432\u0430\u043D", "stemmer: \"\u0418\u0432\u0430\u043D\u043E\u043C\" stems to \"\u0438\u0432\u0430\u043D\"");
            CheckEq(Stemmer.Stem("\u0418\u0432\u0430\u043D\u0435"), "\u0438\u0432\u0430\u043D", "stemmer: \"\u0418\u0432\u0430\u043D\u0435\" stems to \"\u0438\u0432\u0430\u043D\"");
            CheckEq(Stemmer.Stem("\u0438\u0432\u0430"), "\u0438\u0432", "stemmer: \"\u0438\u0432\u0430\" is NOT the stem of \"\u0438\u0432\u0430\u043D\"");
            CheckEq(Stemmer.Stem("\u0451\u043B\u043A\u0430"), Stemmer.Stem("\u0435\u043B\u043A\u0430"), "stemmer: \"\u0451\" and \"\u0435\" spellings have the same stem");
            CheckEq(Stemmer.Stem("Swift"), "swift", "stemmer: English lowercase routing");
            CheckEq(Stemmer.Stem("swifts"), "swift", "stemmer: Porter strips the plural -s");
            CheckEq(Stemmer.Stem("running"), "run", "stemmer: Porter step 1b (running -> run)");
            CheckEq(Stemmer.Stem("runs"), "run", "stemmer: Porter step 1a (runs -> run)");
            CheckEq(Stemmer.Stem("happiness"), "happi", "stemmer: Porter step 1c");
            CheckEq(Stemmer.Stem("7"), "7", "stemmer: digits are returned unchanged");
            CheckEq(Stemmer.Stem("\u044F"), "\u044F", "stemmer: a single Russian letter is returned unchanged");
            CheckEq(Stemmer.Stem("\u0438\u0432\u0430\u043D2"), "\u0438\u0432\u0430\u043D2", "stemmer: mixed letter+digit text is not stemmed");
            CheckEq(Stemmer.Stem("C++"), "c++", "stemmer: code-like tokens are only normalized");
            Check(Stemmer.StemsMatch("\u0438\u0432\u0430", "\u0438\u0432\u0430\u043D"), "stemmer: the documented one-letter prefix tolerance (\u0438\u0432\u0430 ~ \u0438\u0432\u0430\u043D)", "");
            Check(!Stemmer.StemsMatch("\u0438\u0432", "\u0438\u0432\u0430"), "stemmer: the prefix tolerance requires >= 3 letters in the shorter stem", "");

            // (c) Porter classic cases (published Porter vocabulary examples)
            string[,] porterCases = new string[,]
            {
                { "caresses", "caress" }, { "ponies", "poni" }, { "ties", "ti" },
                { "agreed", "agre" }, { "plastered", "plaster" }, { "motoring", "motor" },
                { "conflated", "conflat" }, { "troubled", "troubl" }, { "sized", "size" },
                { "hopping", "hop" }, { "tanned", "tan" }, { "falling", "fall" },
                { "filing", "file" }, { "happy", "happi" }, { "relational", "relat" },
                { "conditional", "condit" }, { "vietnamization", "vietnam" },
                { "decisiveness", "decis" }, { "hopefulness", "hope" },
                { "formaliti", "formal" }, { "sensibiliti", "sensibl" },
                { "triplicate", "triplic" }, { "formalize", "formal" },
                { "electrical", "electr" }, { "adjustable", "adjust" },
                { "replacement", "replac" }, { "dependent", "depend" },
                { "adoption", "adopt" }, { "effective", "effect" },
                { "bowdlerize", "bowdler" }, { "probate", "probat" },
            };
            int porterBad = 0;
            string porterFirst = null;
            for (int i = 0; i < porterCases.GetLength(0); i++)
            {
                string got = Stemmer.English(porterCases[i, 0]);
                if (got != porterCases[i, 1])
                {
                    porterBad++;
                    if (porterFirst == null)
                        porterFirst = porterCases[i, 0] + ": expected " + Show(porterCases[i, 1]) + " got " + Show(got);
                }
            }
            Check(porterBad == 0, "stemmer: Porter matches all published vocabulary cases",
                  "cases=" + porterCases.GetLength(0) + " mismatches=" + porterBad
                  + (porterFirst == null ? "" : " first=" + porterFirst));

            // (d) WordDictionary stem matching: one added word protects all of its forms
            List<string> ivanWords = new List<string>();
            ivanWords.Add("\u0438\u0432\u0430\u043D");
            Check(WordDictionary.ContainsStem(ivanWords, "\u0418\u0432\u0430\u043D\u0430"), "dictionary: \"\u0418\u0432\u0430\u043D\u0430\" matches the added \"\u0418\u0432\u0430\u043D\"", "");
            Check(WordDictionary.ContainsStem(ivanWords, "\u0418\u0432\u0430\u043D\u0443"), "dictionary: \"\u0418\u0432\u0430\u043D\u0443\" matches the added \"\u0418\u0432\u0430\u043D\"", "");
            Check(WordDictionary.ContainsStem(ivanWords, "\u0418\u0432\u0430\u043D\u043E\u043C"), "dictionary: \"\u0418\u0432\u0430\u043D\u043E\u043C\" matches the added \"\u0418\u0432\u0430\u043D\"", "");
            Check(WordDictionary.ContainsStem(ivanWords, "\u0418\u0432\u0430\u043D\u0435"), "dictionary: \"\u0418\u0432\u0430\u043D\u0435\" matches the added \"\u0418\u0432\u0430\u043D\"", "");
            Check(!WordDictionary.ContainsStem(ivanWords, "\u0438\u0432\u0430"), "dictionary: \"\u0438\u0432\u0430\" is NOT protected by \"\u0418\u0432\u0430\u043D\"", "");
            Check(WordDictionary.ContainsStem(ivanWords, "\u0438\u0432\u0430\u043D!"), "dictionary: the word-key match still works with punctuation", "");
            Check(!WordDictionary.ContainsStem(ivanWords, "\u0438\u0432\u0430\u043D\u0433\u0430\u0439"), "dictionary: an unrelated longer word is not protected", "");
            Check(WordDictionary.StemMatches("\u0418\u0432\u0430\u043D", "\u0418\u0432\u0430\u043D\u0443"), "dictionary: StemMatches(\"\u0418\u0432\u0430\u043D\", \"\u0418\u0432\u0430\u043D\u0443\")", "");
            Check(!WordDictionary.StemMatches("\u0438\u0432\u0430", "\u0438\u0432\u0430\u043D"), "dictionary: StemMatches(\"\u0438\u0432\u0430\", \"\u0438\u0432\u0430\u043D\") is false", "");

            List<string> swiftWords = new List<string>();
            swiftWords.Add("swift");
            Check(WordDictionary.ContainsStem(swiftWords, "swifts"), "dictionary: English forms match too (swift -> swifts)", "");
            Check(!WordDictionary.ContainsStem(swiftWords, "swiftly"), "dictionary: unrelated English words are not protected", "");

            List<string> singleWords = new List<string>();
            singleWords.Add("\u044F");
            singleWords.Add("7");
            Check(WordDictionary.ContainsStem(singleWords, "\u044F"), "dictionary: a single letter still matches exactly", "");
            Check(WordDictionary.ContainsStem(singleWords, "7"), "dictionary: a digit still matches exactly", "");
            Check(!WordDictionary.ContainsStem(singleWords, "77"), "dictionary: digits are never stemmed", "");

            List<string> learnedForms = new List<string>();
            learnedForms.Add("\u0438\u0432\u0430\u043D");
            Check(WordDictionary.ContainsStem(learnedForms, "\u0438\u0432\u0430\u043D\u0430"), "dictionary: word forms work in learnedWords as well", "");

            // (e) detector integration (userWords / learnedWords by stem)
            AppConfig formsCfg = new AppConfig();
            formsCfg.UserWords.Add("\u0418\u0432\u0430\u043D");
            formsCfg.Normalize();
            Detector formsDet = new Detector(models, DetectorOptions.FromConfig(formsCfg));
            Decision dForm1 = formsDet.Decide("\u0438\u0432\u0430\u043D\u0430", "ru");
            Check(!dForm1.Convert && dForm1.Reason == "user-word",
                  "detector: a form of a user word is kept (reason user-word)",
                  "convert=" + dForm1.Convert + " reason=" + dForm1.Reason);
            Decision dForm2 = formsDet.Decide("\u0438\u0432\u0430\u043D\u0443", "ru");
            Check(!dForm2.Convert && dForm2.Reason == "user-word",
                  "detector: \"\u0418\u0432\u0430\u043D\u0443\" is kept by the stem match", "reason=" + dForm2.Reason);
            Check(formsDet.Decide("\u0438\u0432\u0430", "ru").Reason != "user-word",
                  "detector: \"\u0438\u0432\u0430\" is not caught by the \"\u0418\u0432\u0430\u043D\" entry", formsDet.Decide("\u0438\u0432\u0430", "ru").Reason);
            AppConfig formsTargetCfg = new AppConfig();
            formsTargetCfg.UserWords.Add("\u043F\u0440\u0438\u0432\u0435\u0442\u0430");
            Detector formsTargetDet = new Detector(models, DetectorOptions.FromConfig(formsTargetCfg));
            Decision dFormTarget = formsTargetDet.Decide("ghbdtn", "en");
            Check(dFormTarget.Convert && dFormTarget.Reason == "user-word-target",
                  "detector: a WORD FORM of a user word is a valid conversion target",
                  "convert=" + dFormTarget.Convert + " reason=" + dFormTarget.Reason);
            AppConfig formsLearnedCfg = new AppConfig();
            Check(formsLearnedCfg.LearnWord("\u0418\u0432\u0430\u043D"), "learnedWords: the name is stored", "");
            Check(!formsLearnedCfg.LearnWord("\u0418\u0432\u0430\u043D\u0430"),
                  "learnedWords: a form of an already protected word is not stored twice (stem match)", "");
            Detector formsLearnedDet = new Detector(models, DetectorOptions.FromConfig(formsLearnedCfg));
            Check(!formsLearnedDet.Decide("\u0438\u0432\u0430\u043D\u0443", "ru").Convert,
                  "learnedWords: a form of a learned word is kept", "");
            AppConfig liveFormsCfg = new AppConfig();
            Detector liveFormsDet = new Detector(models, DetectorOptions.FromConfig(liveFormsCfg));
            Check(liveFormsDet.Decide("\u0438\u0432\u0430\u043D\u0443", "ru").Reason != "user-word",
                  "live stems: nothing is protected before the word is added", "");
            liveFormsCfg.UserWords.Add("\u0438\u0432\u0430\u043D");
            Check(liveFormsDet.Decide("\u0438\u0432\u0430\u043D\u0443", "ru").Reason == "user-word",
                  "live stems: the shared list is matched immediately (no SyncFromConfig needed)", "");
            WordDictionary.SyncFromConfig(formsCfg);
            CheckEq(WordDictionary.StemOf("\u0418\u0432\u0430\u043D\u0430"), "\u0438\u0432\u0430", "dictionary: SyncFromConfig warms the stem cache");

            // ---- [8/18] word buffer behaviour ----
            Console.WriteLine();
            Console.WriteLine("[8/18] word buffer (pipeline state machine, no hook installed)");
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

            // ---- [9/18] JSON + hotkey parsing ----
            Console.WriteLine();
            Console.WriteLine("[9/18] JSON reader/writer and hotkey parsing");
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

            // ---- [10/18] pipeline integration (simulated key events) ----
            Console.WriteLine();
            Console.WriteLine("[10/18] pipeline integration (simulated key events; hook not installed, no input sent)");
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

            // v0.10: single letters convert only on dictionary evidence ("b" -> "и")
            Detector singleDet = new Detector(models, DetectorOptions.FromConfig(pipeCfg));
            Check(singleDet.Decide("b", "en").Convert, "detector: single 'b' converts to 'и'", "");
            Check(!singleDet.Decide("a", "en").Convert, "detector: single 'a' stays (EN word)", "");
            Check(!singleDet.Decide("\u044f", "ru").Convert, "detector: single 'я' stays (RU word)", "");
            Check(!singleDet.Decide("\u0432", "ru").Convert, "detector: single 'в' stays (RU word)", "");
            Check(!singleDet.Decide("C++", "en").Convert, "detector: 'C++' (letter + symbols) is never converted", "");
            Check(!singleDet.Decide("v[", "en").Convert, "detector: 'v[' (letter + symbol) is never converted", "");

            // v0.10.1: EVERY single letter is covered explicitly (26 EN + 33 RU)
            string[] singleConvertEn = new string[] { "b", "c", "d", "e", "f", "g", "j", "r", "z" };
            string[] singleKeepEn = new string[] { "a", "h", "i", "k", "l", "m", "n", "o", "p", "q", "s", "t", "u", "v", "w", "x", "y" };
            Check(singleConvertEn.Length + singleKeepEn.Length == 26,
                  "single-letter table covers all 26 EN letters",
                  "convert=" + singleConvertEn.Length + " keep=" + singleKeepEn.Length);
            for (int si = 0; si < singleConvertEn.Length; si++)
            {
                Decision sd = singleDet.Decide(singleConvertEn[si], "en");
                Check(sd.Convert && sd.Reason == "single-letter-convert",
                      "single EN '" + singleConvertEn[si] + "' converts to RU",
                      "reason=" + sd.Reason + " converted=" + sd.Converted);
            }
            for (int si = 0; si < singleKeepEn.Length; si++)
            {
                Decision sd = singleDet.Decide(singleKeepEn[si], "en");
                Check(!sd.Convert, "single EN '" + singleKeepEn[si] + "' stays", "reason=" + sd.Reason);
            }
            Check(singleDet.Decide("f", "en").Converted == "\u0430", "single 'f' -> RU 'а'",
                  singleDet.Decide("f", "en").Converted);
            Check(singleDet.Decide("e", "en").Converted == "\u0443", "single 'e' -> RU 'у'",
                  singleDet.Decide("e", "en").Converted);

            string[] singleConvertRu = new string[] { "\u0444", "\u0448" }; // ф -> a, ш -> i
            string[] singleKeepRu = new string[] {
                "\u0430", "\u0431", "\u0432", "\u0433", "\u0434", "\u0435", "\u0436", "\u0437",
                "\u0438", "\u0439", "\u043a", "\u043b", "\u043c", "\u043d", "\u043e", "\u043f",
                "\u0440", "\u0441", "\u0442", "\u0443", "\u0445", "\u0446", "\u0447", "\u0449",
                "\u044a", "\u044b", "\u044c", "\u044d", "\u044e", "\u044f", "\u0451" };
            Check(singleConvertRu.Length + singleKeepRu.Length == 33,
                  "single-letter table covers all 33 RU letters",
                  "convert=" + singleConvertRu.Length + " keep=" + singleKeepRu.Length);
            for (int si = 0; si < singleConvertRu.Length; si++)
            {
                Decision sd = singleDet.Decide(singleConvertRu[si], "ru");
                Check(sd.Convert && sd.Reason == "single-letter-convert",
                      "single RU '" + singleConvertRu[si] + "' converts to EN",
                      "reason=" + sd.Reason + " converted=" + sd.Converted);
            }
            for (int si = 0; si < singleKeepRu.Length; si++)
            {
                Decision sd = singleDet.Decide(singleKeepRu[si], "ru");
                Check(!sd.Convert, "single RU '" + singleKeepRu[si] + "' stays", "reason=" + sd.Reason);
            }

            RecordingCorrector recSingle = new RecordingCorrector();
            KeyboardPipeline pipeSingle = new KeyboardPipeline(pipeCfg, pipeDetector, recSingle);
            FeedLetters(pipeSingle, "b", "en", fakeHwnd, null);
            PressVk(pipeSingle, Native.VK_SPACE, false, "en", fakeHwnd, null);
            CheckPlan(recSingle, 0, 1, "\u0438", "ru", "pipeline: 'b' + space converts to 'и'");
            FeedLetters(pipeSingle, "a", "en", fakeHwnd, null);
            PressVk(pipeSingle, Native.VK_SPACE, false, "en", fakeHwnd, null);
            Check(recSingle.Retypes.Count == 1, "pipeline: 'a' + space is kept", "retypes=" + recSingle.Retypes.Count);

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

            // ---- [11/18] double Left Shift layout toggle ----
            Console.WriteLine();
            Console.WriteLine("[11/18] double Left Shift layout toggle (simulated key events, no hook, no input)");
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

            // (19) v0.11 pinned-by-user: a manual toggle is not undone by the next terminator
            string pinTempDir = Path.Combine(Path.GetTempPath(), "keyflow-pin-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(pinTempDir);
                string pinLog = Path.Combine(pinTempDir, "pin.log");
                Logger.Init(pinLog, true);
                long pinClock = 9900000;
                AppConfig pinCfg = new AppConfig();
                pinCfg.Enabled = true;
                pinCfg.Mode = AppConfig.ModeActive;
                pinCfg.LogDecisions = true;
                pinCfg.LearningEnabled = false;
                Detector pinDet = new Detector(models, DetectorOptions.FromConfig(pinCfg));
                RecordingCorrector recPin = new RecordingCorrector();
                KeyboardPipeline pipePin = new KeyboardPipeline(pinCfg, pinDet, recPin,
                    delegate { return pinClock; }, new GameDetector(pinCfg, new FakeWindowProbe()));

                // the reported bug: type "next" (EN keys, wrong layout), double Shift fixes it
                // to the RU "\u0442\u0443\u0447\u0435", and Enter used to convert it back to "next"
                FeedLetters(pipePin, "next", "en", fakeHwnd, null);
                CheckEq(pipePin.CurrentBuffer, "next", "pinned: the buffer holds the EN-typed word");
                DoubleShiftTap(pipePin, fakeHwnd, null, pinClock);
                CheckPlan(recPin, 0, 4, "\u0442\u0443\u0447\u0435", "ru", "pinned: double Shift converts \"next\" to the RU \"\u0442\u0443\u0447\u0435\"");
                Check(pipePin.PinActive && pipePin.PinnedText == "\u0442\u0443\u0447\u0435",
                      "pinned: the toggled text is remembered (pinnedText)", pipePin.PinnedText);
                PressVk(pipePin, Native.VK_RETURN, false, "ru", fakeHwnd, null);
                Check(recPin.Retypes.Count == 1,
                      "pinned: Enter does NOT convert the manually toggled word back", "retypes=" + recPin.Retypes.Count);
                Check(pipePin.PinnedSkips == 1, "pinned: the skipped auto-conversion is counted", "skips=" + pipePin.PinnedSkips);
                Check(pipePin.CurrentBuffer.Length == 0, "pinned: the terminator still resets the buffer", "");
                Check(!pipePin.PinActive, "pinned: the protection is one-shot", "");

                // the protection does not leak into the NEXT word
                FeedLetters(pipePin, "ghbdtn", "en", fakeHwnd, null);
                PressVk(pipePin, Native.VK_SPACE, false, "en", fakeHwnd, null);
                CheckPlan(recPin, 1, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru",
                          "pinned: a different word is still auto-converted normally");

                // the pin expires after 10 s
                long pinClock2 = 9910000;
                AppConfig pinExpCfg = pinCfg.Clone();
                pinExpCfg.UserWords.Clear();
                RecordingCorrector recPinExp = new RecordingCorrector();
                KeyboardPipeline pipePinExp = new KeyboardPipeline(pinExpCfg,
                    new Detector(models, DetectorOptions.FromConfig(pinExpCfg)), recPinExp,
                    delegate { return pinClock2; }, new GameDetector(pinExpCfg, new FakeWindowProbe()));
                FeedLetters(pipePinExp, "next", "en", fakeHwnd, null);
                DoubleShiftTap(pipePinExp, fakeHwnd, null, pinClock2);
                CheckPlan(recPinExp, 0, 4, "\u0442\u0443\u0447\u0435", "ru", "pinned: the timeout test toggles first");
                pinClock2 += KeyboardPipeline.PinLifetimeMs + 1;
                PressVk(pipePinExp, Native.VK_RETURN, false, "ru", fakeHwnd, null);
                CheckPlan(recPinExp, 1, 4, "next", "en",
                          "pinned: after PinLifetimeMs the auto-conversion happens again (pin expired)");

                // a focus change drops the pin
                long pinClock3 = 9920000;
                AppConfig pinFocusCfg = pinCfg.Clone();
                RecordingCorrector recPinFocus = new RecordingCorrector();
                KeyboardPipeline pipePinFocus = new KeyboardPipeline(pinFocusCfg,
                    new Detector(models, DetectorOptions.FromConfig(pinFocusCfg)), recPinFocus,
                    delegate { return pinClock3; }, new GameDetector(pinFocusCfg, new FakeWindowProbe()));
                FeedLetters(pipePinFocus, "next", "en", fakeHwnd, null);
                DoubleShiftTap(pipePinFocus, fakeHwnd, null, pinClock3);
                CheckPlan(recPinFocus, 0, 4, "\u0442\u0443\u0447\u0435", "ru", "pinned: focus test toggles first");
                Check(pipePinFocus.PinActive, "pinned: the pin is active before the focus change", "");
                pipePinFocus.NotifyFocusChanged();
                Check(!pipePinFocus.PinActive, "pinned: a focus change drops the pin", "");
                FeedLetters(pipePinFocus, "next", "ru", fakeHwnd, null);
                PressVk(pipePinFocus, Native.VK_RETURN, false, "ru", fakeHwnd, null);
                CheckPlan(recPinFocus, 1, 4, "next", "en",
                          "pinned: after the focus change the word is converted again (no pin)");

                // segment path: auto-correction at the space, gesture back, Enter -> no re-conversion
                long pinClock4 = 9930000;
                AppConfig pinSegCfg = pinCfg.Clone();
                RecordingCorrector recPinSeg = new RecordingCorrector();
                KeyboardPipeline pipePinSeg = new KeyboardPipeline(pinSegCfg,
                    new Detector(models, DetectorOptions.FromConfig(pinSegCfg)), recPinSeg,
                    delegate { return pinClock4; }, new GameDetector(pinSegCfg, new FakeWindowProbe()));
                FeedLetters(pipePinSeg, "ghbdtn", "en", fakeHwnd, null);
                PressVk(pipePinSeg, Native.VK_SPACE, false, "en", fakeHwnd, null);
                CheckPlan(recPinSeg, 0, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru", "pinned segment: auto-correction happened");
                DoubleShiftTap(pipePinSeg, fakeHwnd, null, pinClock4);
                CheckPlan(recPinSeg, 1, 7, "ghbdtn ", "en", "pinned segment: the gesture restores the typed text");
                Check(pipePinSeg.PinActive && pipePinSeg.PinnedText == "ghbdtn",
                      "pinned segment: the converted word (without separator) is pinned", pipePinSeg.PinnedText);
                PressVk(pipePinSeg, Native.VK_RETURN, false, "en", fakeHwnd, null);
                Check(recPinSeg.Retypes.Count == 2,
                      "pinned segment: Enter after the segment toggle re-converts nothing", "retypes=" + recPinSeg.Retypes.Count);
                Check(!pipePinSeg.PinActive, "pinned segment: Enter consumes the pin", "");

                Logger.Flush(); // v0.15: the log is written by a background thread
                string pinLogText = File.Exists(pinLog) ? File.ReadAllText(pinLog, Encoding.UTF8) : "";
                Check(pinLogText.Contains("pinned-by-user"), "pinned: the log mentions pinned-by-user", "");
                Check(pinLogText.Contains("auto-conversion skipped: the word was toggled manually"),
                      "pinned: the documented log line is written", "");
            }
            finally
            {
                Logger.Init(null, true);
                try { if (Directory.Exists(pinTempDir)) Directory.Delete(pinTempDir, true); } catch { }
            }

            // ---- v0.14: domain suffix after a dot ("reg.ru" stays "reg.ru") ----
            Console.WriteLine();
            Console.WriteLine("[domain] domain suffix context after a dot (v0.14)");
            Mark("domain suffix");
            long domClock = 9300000;
            AppConfig domCfg = new AppConfig();
            domCfg.Enabled = true;
            domCfg.Mode = AppConfig.ModeActive;
            domCfg.LogDecisions = false;
            domCfg.LearningEnabled = false;
            Detector domDet = new Detector(models, DetectorOptions.FromConfig(domCfg));
            RecordingCorrector recDom = new RecordingCorrector();
            KeyboardPipeline pipeDom = new KeyboardPipeline(domCfg, domDet, recDom,
                delegate { return domClock; }, new GameDetector(domCfg, new FakeWindowProbe()));

            // (a) "reg.ru" typed in the EN layout: the "ru" after the dot is a TLD -> kept
            FeedLetters(pipeDom, "reg", "en", fakeHwnd, null);
            PressVk(pipeDom, Native.VK_OEM_PERIOD, false, "en", fakeHwnd, null);
            domClock += 200;
            FeedLetters(pipeDom, "ru", "en", fakeHwnd, null);
            PressVk(pipeDom, Native.VK_SPACE, false, "en", fakeHwnd, null);
            Check(recDom.Retypes.Count == 0,
                  "domain: \"reg.ru\" in EN is kept (not turned into reg.\u043a\u0433)",
                  "retypes=" + recDom.Retypes.Count);

            // (b) the same address typed in the RU layout (physical r-u = "\u043a\u0433") -> converted to "ru"
            domClock += 2000;
            FeedLetters(pipeDom, "reg", "en", fakeHwnd, null);
            PressVk(pipeDom, Native.VK_OEM_PERIOD, false, "en", fakeHwnd, null);
            domClock += 200;
            FeedLetters(pipeDom, "ru", "ru", fakeHwnd, null);
            PressVk(pipeDom, Native.VK_SPACE, false, "ru", fakeHwnd, null);
            CheckPlan(recDom, 0, 2, "ru", "en",
                      "domain: \"reg.\u043a\u0433\" typed in RU is converted to \"reg.ru\"");

            // (c) the Cyrillic TLD \u0440\u0444: \"\u0434\u043e\u043c\u0435\u043d.\u0440\u0444\" stays as typed
            domClock += 2000;
            FeedLetters(pipeDom, "ljvty", "ru", fakeHwnd, null);
            PressVk(pipeDom, Native.VK_OEM_PERIOD, false, "ru", fakeHwnd, null);
            domClock += 200;
            FeedLetters(pipeDom, "ha", "ru", fakeHwnd, null);
            PressVk(pipeDom, Native.VK_SPACE, false, "ru", fakeHwnd, null);
            Check(recDom.Retypes.Count == 1,
                  "domain: \"\u0434\u043e\u043c\u0435\u043d.\u0440\u0444\" is kept as typed",
                  "retypes=" + recDom.Retypes.Count);

            // (d) after \"reg. \" (dot then space) the context is gone: \"ru\" -> \"\u043a\u0433\" as before
            domClock += 2000;
            FeedLetters(pipeDom, "reg", "en", fakeHwnd, null);
            PressVk(pipeDom, Native.VK_OEM_PERIOD, false, "en", fakeHwnd, null);
            PressVk(pipeDom, Native.VK_SPACE, false, "en", fakeHwnd, null);
            domClock += 200;
            FeedLetters(pipeDom, "ru", "en", fakeHwnd, null);
            PressVk(pipeDom, Native.VK_SPACE, false, "en", fakeHwnd, null);
            CheckPlan(recDom, 1, 2, "\u043a\u0433", "ru",
                      "domain: after a space the dot context is gone (ru -> \u043a\u0433 as before)");

            // (e) a non-TLD token after the dot is still decided by the detector (ghbdtn -> \u043f\u0440\u0438\u0432\u0435\u0442)
            domClock += 2000;
            FeedLetters(pipeDom, "reg", "en", fakeHwnd, null);
            PressVk(pipeDom, Native.VK_OEM_PERIOD, false, "en", fakeHwnd, null);
            domClock += 200;
            FeedLetters(pipeDom, "ghbdtn", "en", fakeHwnd, null);
            PressVk(pipeDom, Native.VK_SPACE, false, "en", fakeHwnd, null);
            CheckPlan(recDom, 2, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru",
                      "domain: a non-TLD token after the dot is still converted by the detector");
            Check(pipeDom.DomainContextHits == 2,
                  "domain: the rule fired exactly for the two TLD cases", "hits=" + pipeDom.DomainContextHits);


            // ---- v0.15: real ccTLD list + Latin-word-before-dot gate ----------------
            Check(!DomainSuffix.IsTld("jy") && !DomainSuffix.IsTld("lf") && !DomainSuffix.IsTld("vs"),
                  "domain: junk pairs from RU words after a dot are not TLDs (jy, lf, vs)", "");
            Check(DomainSuffix.IsTld("ru") && DomainSuffix.IsTld("yt") && DomainSuffix.IsTld("su")
                  && DomainSuffix.IsTld("uk") && DomainSuffix.IsTld("com") && DomainSuffix.IsTld("\u0440\u0444"),
                  "domain: real ccTLDs and generic TLDs are still recognised", "");
            Check(DomainSuffix.CcTldCount == 248, "domain: the ccTLD list holds all 248 two-letter IANA TLDs",
                  "count=" + DomainSuffix.CcTldCount);
            Check(DomainSuffix.IsLatinHostLabel("reg") && DomainSuffix.IsLatinHostLabel("my-site.ru")
                  && !DomainSuffix.IsLatinHostLabel("\u043f\u0440\u0438\u0432\u0435\u0442") && !DomainSuffix.IsLatinHostLabel("re g"),
                  "domain: host-label test accepts Latin labels only", "");

            // (f) "\u043a\u043e\u043d\u0435\u0446.\u043e\u043d" typed in RU (physical rjytw.jy): .jy does not exist -> detector keeps the word
            domClock += 2000;
            int domCountBefore = recDom.Retypes.Count;
            FeedLetters(pipeDom, "rjytw", "ru", fakeHwnd, null);
            PressVk(pipeDom, Native.VK_OEM_PERIOD, false, "ru", fakeHwnd, null);
            domClock += 200;
            FeedLetters(pipeDom, "jy", "ru", fakeHwnd, null);
            PressVk(pipeDom, Native.VK_SPACE, false, "ru", fakeHwnd, null);
            Check(recDom.Retypes.Count == domCountBefore,
                  "domain: \"\u043a\u043e\u043d\u0435\u0446.\u043e\u043d\" typed in RU stays a Russian word (no .jy garbage)",
                  "retypes=" + recDom.Retypes.Count + " last=" + (recDom.Retypes.Count > 0 ? recDom.Retypes[recDom.Retypes.Count - 1] : ""));

            // (g) "\u0434\u0430.\u043d\u0435" typed in RU (physical lf.yt): .yt IS a real ccTLD, but the word before the dot is not Latin
            domClock += 2000;
            int domCountBefore2 = recDom.Retypes.Count;
            FeedLetters(pipeDom, "lf", "ru", fakeHwnd, null);
            PressVk(pipeDom, Native.VK_OEM_PERIOD, false, "ru", fakeHwnd, null);
            domClock += 200;
            FeedLetters(pipeDom, "yt", "ru", fakeHwnd, null);
            PressVk(pipeDom, Native.VK_SPACE, false, "ru", fakeHwnd, null);
            bool madeYt = false;
            for (int ri = domCountBefore2; ri < recDom.Retypes.Count; ri++) if (recDom.Retypes[ri].Contains("|yt|") || recDom.Retypes[ri].EndsWith("|yt")) madeYt = true;
            Check(!madeYt, "domain: \"\u0434\u0430.\u043d\u0435\" in RU is not converted into \"\u0434\u0430.yt\" (Latin word before the dot is required)",
                  "retypes=" + recDom.Retypes.Count + (recDom.Retypes.Count > domCountBefore2 ? " last=" + recDom.Retypes[recDom.Retypes.Count - 1] : ""));

            // (h) "\u043e\u043a.\u043c\u044b" (physical jr.vs): neither .jr nor .vs exist -> untouched
            domClock += 2000;
            int domCountBefore3 = recDom.Retypes.Count;
            FeedLetters(pipeDom, "jr", "ru", fakeHwnd, null);
            PressVk(pipeDom, Native.VK_OEM_PERIOD, false, "ru", fakeHwnd, null);
            domClock += 200;
            FeedLetters(pipeDom, "vs", "ru", fakeHwnd, null);
            PressVk(pipeDom, Native.VK_SPACE, false, "ru", fakeHwnd, null);
            Check(recDom.Retypes.Count == domCountBefore3, "domain: \"\u043e\u043a.\u043c\u044b\" typed in RU stays untouched",
                  "retypes=" + recDom.Retypes.Count);

            // (i) a genuine Latin address typed in RU is still converted: reg.<\u043a\u0433> -> reg.ru after the new gate
            domClock += 2000;
            int domCountBefore4 = recDom.Retypes.Count;
            FeedLetters(pipeDom, "reg", "en", fakeHwnd, null);
            PressVk(pipeDom, Native.VK_OEM_PERIOD, false, "en", fakeHwnd, null);
            domClock += 200;
            FeedChars(pipeDom, "\u043a\u0433", "ru", fakeHwnd, null);
            PressVk(pipeDom, Native.VK_SPACE, false, "ru", fakeHwnd, null);
            CheckPlan(recDom, domCountBefore4, 2, "ru", "en", "domain: Latin word + RU-typed \"\u043a\u0433\" still becomes \"ru\" with the v0.15 gate");

            // ---- [12/18] stuck Shift normalization (v0.11) ----
            Console.WriteLine();
            Console.WriteLine("[12/18] stuck Shift case fix (v0.11, pure module + simulated key events)");
            Mark("stuck shift");
            long stuckClock = 9100000;
            AppConfig stuckCfg = new AppConfig();
            stuckCfg.Enabled = true;
            stuckCfg.Mode = AppConfig.ModeActive;
            stuckCfg.LogDecisions = false;
            stuckCfg.LearningEnabled = false;
            Detector stuckDet = new Detector(models, DetectorOptions.FromConfig(stuckCfg));

            // (a) the pure rule
            CheckEq(StuckShift.Suggest("\u0421\u041b\u043e\u0432\u043e", "ru", stuckDet.IsKnownWord), "\u0421\u043b\u043e\u0432\u043e",
                    "stuck shift: \"SLovo\" -> \"Slovo\" when \"slovo\" is a known RU word");
            CheckEq(StuckShift.Suggest("\u0421\u041b\u0438\u0448\u043a\u043e\u043c", "ru", stuckDet.IsKnownWord), "\u0421\u043b\u0438\u0448\u043a\u043e\u043c",
                    "stuck shift: a longer word is fixed too");
            Check(StuckShift.Suggest("\u0421\u041b\u043e\u0432\u043e", "ru",
                      delegate(string w, string l) { return false; }) == null,
                  "stuck shift: not fixed when the lower-case form is not a known word", "");
            Check(StuckShift.Suggest("\u0421\u0428\u0410", "ru", stuckDet.IsKnownWord) == null,
                  "stuck shift: the all-caps abbreviation \"SShA\" is untouched", "");
            Check(StuckShift.Suggest("\u041f\u0420\u0418\u0412\u0415\u0422", "ru", stuckDet.IsKnownWord) == null,
                  "stuck shift: the all-caps \"PRIVET\" is untouched", "");
            Check(StuckShift.Suggest("Hello", "en", stuckDet.IsKnownWord) == null,
                  "stuck shift: \"Hello\" is untouched", "");
            Check(StuckShift.Suggest("McDonald", "en", stuckDet.IsKnownWord) == null,
                  "stuck shift: CamelCase \"McDonald\" is untouched", "");
            Check(StuckShift.Suggest("\u0441\u041b\u043e\u0432\u043e", "ru", stuckDet.IsKnownWord) == null,
                  "stuck shift: a lower-case first letter is not a candidate", "");
            Check(StuckShift.Suggest("\u0421\u041b\u043e\u0432\u043e1", "ru", stuckDet.IsKnownWord) == null,
                  "stuck shift: a digit in the word disables the fix", "");
            CheckEq(StuckShift.Suggest("HEllo", "en", stuckDet.IsKnownWord), "Hello",
                    "stuck shift: \"HEllo\" -> \"Hello\" in English");
            Check(StuckShift.Suggest("HEllo", "ru", stuckDet.IsKnownWord) == null,
                  "stuck shift: the candidate must be a word of the CURRENT layout", "");

            // (b) pipeline: the retype plan on the terminator (active mode)
            RecordingCorrector recStuck = new RecordingCorrector();
            KeyboardPipeline pipeStuck = new KeyboardPipeline(stuckCfg, stuckDet, recStuck,
                delegate { return stuckClock; }, new GameDetector(stuckCfg, new FakeWindowProbe()));
            FeedChars(pipeStuck, "\u0421\u041b\u043e\u0432\u043e", "ru", fakeHwnd, null);
            CheckEq(pipeStuck.CurrentBuffer, "\u0421\u041b\u043e\u0432\u043e", "stuck shift: the buffer holds the typo");
            PressVk(pipeStuck, Native.VK_SPACE, false, "ru", fakeHwnd, null);
            CheckPlan(recStuck, 0, 5, "\u0421\u043b\u043e\u0432\u043e", "ru",
                      "stuck shift: the word is reprinted as \"Slovo\" (layout unchanged)");
            Check(pipeStuck.CaseFixes == 1, "stuck shift: the CaseFixes counter", "got " + pipeStuck.CaseFixes);
            LastSegmentRecord stuckSeg = pipeStuck.PeekSegment(fakeHwnd, stuckClock);
            Check(stuckSeg != null && stuckSeg.Text == "\u0421\u043b\u043e\u0432\u043e" && stuckSeg.Layout == "ru",
                  "stuck shift: the last segment remembers the fixed text",
                  stuckSeg == null ? "(null)" : Show(stuckSeg.Text) + "/" + stuckSeg.Layout);
            FeedLetters(pipeStuck, "ghbdtn", "en", fakeHwnd, null);
            PressVk(pipeStuck, Native.VK_SPACE, false, "en", fakeHwnd, null);
            CheckPlan(recStuck, 1, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru",
                      "stuck shift: an ordinary mistype in the same pipeline still converts");

            // (c) no candidate -> no retype at all
            RecordingCorrector recStuck2 = new RecordingCorrector();
            KeyboardPipeline pipeStuck2 = new KeyboardPipeline(stuckCfg, stuckDet, recStuck2,
                delegate { return stuckClock; }, new GameDetector(stuckCfg, new FakeWindowProbe()));
            FeedChars(pipeStuck2, "\u0421\u0428\u0410", "ru", fakeHwnd, null);
            PressVk(pipeStuck2, Native.VK_SPACE, false, "ru", fakeHwnd, null);
            Check(recStuck2.Retypes.Count == 0, "stuck shift: the abbreviation is never retyped",
                  "retypes=" + recStuck2.Retypes.Count);
            FeedChars(pipeStuck2, "Hello", "en", fakeHwnd, null);
            PressVk(pipeStuck2, Native.VK_SPACE, false, "en", fakeHwnd, null);
            Check(recStuck2.Retypes.Count == 0, "stuck shift: a normal capitalized word is never retyped",
                  "retypes=" + recStuck2.Retypes.Count);

            // (d) fixStuckShift=false disables the feature
            AppConfig noStuckCfg = stuckCfg.Clone();
            noStuckCfg.FixStuckShift = false;
            RecordingCorrector recNoStuck = new RecordingCorrector();
            KeyboardPipeline pipeNoStuck = new KeyboardPipeline(noStuckCfg,
                new Detector(models, DetectorOptions.FromConfig(noStuckCfg)), recNoStuck,
                delegate { return stuckClock; }, new GameDetector(noStuckCfg, new FakeWindowProbe()));
            FeedChars(pipeNoStuck, "\u0421\u041b\u043e\u0432\u043e", "ru", fakeHwnd, null);
            PressVk(pipeNoStuck, Native.VK_SPACE, false, "ru", fakeHwnd, null);
            Check(recNoStuck.Retypes.Count == 0, "stuck shift: fixStuckShift=false disables the retype",
                  "retypes=" + recNoStuck.Retypes.Count);

            // (e) monitor mode only logs
            AppConfig monStuckCfg = stuckCfg.Clone();
            monStuckCfg.Mode = AppConfig.ModeMonitor;
            RecordingCorrector recMonStuck = new RecordingCorrector();
            KeyboardPipeline pipeMonStuck = new KeyboardPipeline(monStuckCfg,
                new Detector(models, DetectorOptions.FromConfig(monStuckCfg)), recMonStuck,
                delegate { return stuckClock; }, new GameDetector(monStuckCfg, new FakeWindowProbe()));
            FeedChars(pipeMonStuck, "\u0421\u041b\u043e\u0432\u043e", "ru", fakeHwnd, null);
            PressVk(pipeMonStuck, Native.VK_SPACE, false, "ru", fakeHwnd, null);
            Check(recMonStuck.Retypes.Count == 0 && pipeMonStuck.Decisions >= 1,
                  "stuck shift: monitor mode only analyses, no input is synthesized",
                  "retypes=" + recMonStuck.Retypes.Count);

            // (f) order proof: case fix FIRST, then layout conversion in ONE retype
            AppConfig bothStuckCfg = stuckCfg.Clone();
            bothStuckCfg.UserWords.Add("ckjdj"); // RU "Slovo" converted to EN is "Ckjdj"
            RecordingCorrector recBoth = new RecordingCorrector();
            KeyboardPipeline pipeBoth = new KeyboardPipeline(bothStuckCfg,
                new Detector(models, DetectorOptions.FromConfig(bothStuckCfg)), recBoth,
                delegate { return stuckClock; }, new GameDetector(bothStuckCfg, new FakeWindowProbe()));
            FeedChars(pipeBoth, "\u0421\u041b\u043e\u0432\u043e", "ru", fakeHwnd, null);
            PressVk(pipeBoth, Native.VK_SPACE, false, "ru", fakeHwnd, null);
            CheckPlan(recBoth, 0, 5, "Ckjdj", "en",
                      "stuck shift + layout conversion: one retype carries the case fix, then the conversion");
            Check(bothStuckCfg.UserWords.Contains("ckjdj"), "stuck shift: fixStuckShift works together with userWords", "");

            // ---- [13/18] selection case cycle (v0.12) ----
            Console.WriteLine();
            Console.WriteLine("[13/18] selection case cycle: Lower -> Title -> UPPER (v0.12, fake selection accessor)");
            Mark("case cycle");

            // (a) the pure CaseCycler module
            CheckEq(CaseCycler.Apply("\u043F\u0440\u0438\u0432\u0435\u0442 \u043C\u0438\u0440", CaseCycler.StateTitle), "\u041F\u0440\u0438\u0432\u0435\u0442 \u041C\u0438\u0440",
                    "case cycle: title case (each word)");
            CheckEq(CaseCycler.Apply("\u043F\u0440\u0438\u0432\u0435\u0442 \u043C\u0438\u0440", CaseCycler.StateUpper), "\u041F\u0420\u0418\u0412\u0415\u0422 \u041C\u0418\u0420", "case cycle: upper case");
            CheckEq(CaseCycler.Apply("\u041F\u0420\u0418\u0412\u0415\u0422 \u041C\u0418\u0420", CaseCycler.StateLower), "\u043F\u0440\u0438\u0432\u0435\u0442 \u043C\u0438\u0440", "case cycle: lower case");
            CheckEq(CaseCycler.Next("\u043F\u0440\u0438\u0432\u0435\u0442 \u043C\u0438\u0440"), "\u041F\u0440\u0438\u0432\u0435\u0442 \u041C\u0438\u0440", "case cycle: lower -> title");
            CheckEq(CaseCycler.Next("\u041F\u0440\u0438\u0432\u0435\u0442 \u041C\u0438\u0440"), "\u041F\u0420\u0418\u0412\u0415\u0422 \u041C\u0418\u0420", "case cycle: title -> upper");
            CheckEq(CaseCycler.Next("\u041F\u0420\u0418\u0412\u0415\u0422 \u041C\u0418\u0420"), "\u043F\u0440\u0438\u0432\u0435\u0442 \u043C\u0438\u0440", "case cycle: upper -> lower (full circle)");
            Check(CaseCycler.Detect("\u043F\u0440\u0438\u0432\u0435\u0442 \u043C\u0438\u0440") == CaseCycler.StateLower, "case cycle: detect lower", "");
            Check(CaseCycler.Detect("\u041F\u0440\u0438\u0432\u0435\u0442 \u041C\u0438\u0440") == CaseCycler.StateTitle, "case cycle: detect title", "");
            Check(CaseCycler.Detect("\u041F\u0420\u0418\u0412\u0415\u0422 \u041C\u0418\u0420") == CaseCycler.StateUpper, "case cycle: detect upper", "");
            Check(CaseCycler.Detect("\u041F\u0440\u0418\u0432\u0415\u0442") == CaseCycler.StateUnknown, "case cycle: mixed case is unknown", "");
            CheckEq(CaseCycler.Next("\u041F\u0440\u0418\u0432\u0415\u0442"), "\u041F\u0440\u0438\u0432\u0435\u0442", "case cycle: mixed case -> title");
            CheckEq(CaseCycler.Apply("\u0446\u0435\u043D\u0430 2024!?", CaseCycler.StateTitle), "\u0426\u0435\u043D\u0430 2024!?",
                    "case cycle: digits and punctuation are preserved");
            CheckEq(CaseCycler.Next("\u0426\u0415\u041D\u0410 2024!?"), "\u0446\u0435\u043D\u0430 2024!?", "case cycle: upper -> lower keeps digits/punctuation");
            Check(!CaseCycler.HasLetters("123 !?"), "case cycle: digits/punctuation have no letters", "");
            CheckEq(CaseCycler.Next("123 !?"), "123 !?", "case cycle: text without letters never changes");
            CheckEq(CaseCycler.Next("a"), "A", "case cycle: a single letter still moves (lower -> upper visually)");
            CheckEq(CaseCycler.Next("A"), "a", "case cycle: a single letter never gets stuck");

            // (b) pipeline with a fake selection accessor: the three states by circle
            long ccClock = 30000000;
            AppConfig ccCfg = new AppConfig();
            ccCfg.Enabled = true;
            ccCfg.Mode = AppConfig.ModeActive;
            ccCfg.LogDecisions = true;
            ccCfg.LearningEnabled = false;
            RecordingCorrector recCc = new RecordingCorrector();
            KeyboardPipeline pipeCc = new KeyboardPipeline(ccCfg,
                new Detector(models, DetectorOptions.FromConfig(ccCfg)), recCc,
                delegate { return ccClock; }, new GameDetector(ccCfg, new FakeWindowProbe()));
            FakeSelectionAccessor fakeSel = new FakeSelectionAccessor("\u043F\u0440\u0438\u0432\u0435\u0442 \u043C\u0438\u0440");
            CheckEq(pipeCc.CycleSelectionCase(fakeSel, fakeHwnd, null), "\u041F\u0440\u0438\u0432\u0435\u0442 \u041C\u0438\u0440",
                    "case cycle pipeline: first press -> Title");
            Check(fakeSel.Reads == 1 && fakeSel.Writes == 1, "case cycle pipeline: one read + one write",
                  "reads=" + fakeSel.Reads + " writes=" + fakeSel.Writes);
            CheckEq(pipeCc.CycleSelectionCase(fakeSel, fakeHwnd, null), "\u041F\u0420\u0418\u0412\u0415\u0422 \u041C\u0418\u0420",
                    "case cycle pipeline: second press -> UPPER");
            CheckEq(pipeCc.CycleSelectionCase(fakeSel, fakeHwnd, null), "\u043F\u0440\u0438\u0432\u0435\u0442 \u043C\u0438\u0440",
                    "case cycle pipeline: third press -> lower again (cycle)");
            Check(pipeCc.CaseCycles == 3, "case cycle pipeline: CaseCycles counter", "got " + pipeCc.CaseCycles);
            Check(recCc.Retypes.Count == 0 && recCc.LayoutSwitches.Count == 0,
                  "case cycle pipeline: no layout retype and no layout switch",
                  "retypes=" + recCc.Retypes.Count + " switches=" + recCc.LayoutSwitches.Count);

            // (c) no-op paths
            FakeSelectionAccessor emptySel = new FakeSelectionAccessor("");
            Check(pipeCc.CycleSelectionCase(emptySel, fakeHwnd, null) == null && emptySel.Writes == 0,
                  "case cycle: an empty selection is a no-op", "");
            FakeSelectionAccessor digitSel = new FakeSelectionAccessor("123 !?");
            Check(pipeCc.CycleSelectionCase(digitSel, fakeHwnd, null) == null && digitSel.Writes == 0,
                  "case cycle: a selection without letters is a no-op", "");
            FakeSelectionAccessor failingSel = new FakeSelectionAccessor("\u043F\u0440\u0438\u0432\u0435\u0442");
            failingSel.WriteResult = false;
            Check(pipeCc.CycleSelectionCase(failingSel, fakeHwnd, null) == null,
                  "case cycle: a failed paste is a no-op", "");
            FakeSelectionAccessor unreadableSel = new FakeSelectionAccessor(null);
            unreadableSel.ReadError = "fake copy failure";
            Check(pipeCc.CycleSelectionCase(unreadableSel, fakeHwnd, null) == null,
                  "case cycle: an unreadable selection is a no-op with a logged reason", "");

            // (d) gating: monitor/disabled/game/password never touch the selection
            AppConfig ccMonCfg = ccCfg.Clone();
            ccMonCfg.Mode = AppConfig.ModeMonitor;
            KeyboardPipeline pipeCcMon = new KeyboardPipeline(ccMonCfg,
                new Detector(models, DetectorOptions.FromConfig(ccMonCfg)), new RecordingCorrector(),
                delegate { return ccClock; }, new GameDetector(ccMonCfg, new FakeWindowProbe()));
            FakeSelectionAccessor monSel = new FakeSelectionAccessor("\u043F\u0440\u0438\u0432\u0435\u0442");
            Check(pipeCcMon.CycleSelectionCase(monSel, fakeHwnd, null) == null && monSel.Reads == 0,
                  "case cycle: monitor mode refuses BEFORE reading the selection", "");
            AppConfig ccOffCfg = ccCfg.Clone();
            ccOffCfg.Enabled = false;
            KeyboardPipeline pipeCcOff = new KeyboardPipeline(ccOffCfg,
                new Detector(models, DetectorOptions.FromConfig(ccOffCfg)), new RecordingCorrector(),
                delegate { return ccClock; }, new GameDetector(ccOffCfg, new FakeWindowProbe()));
            FakeSelectionAccessor offSel = new FakeSelectionAccessor("\u043F\u0440\u0438\u0432\u0435\u0442");
            Check(pipeCcOff.CycleSelectionCase(offSel, fakeHwnd, null) == null && offSel.Reads == 0,
                  "case cycle: a disabled pipeline refuses", "");
            AppConfig ccGameCfg = ccCfg.Clone();
            ccGameCfg.GameProcesses.Add("steam.exe");
            KeyboardPipeline pipeCcGame = new KeyboardPipeline(ccGameCfg,
                new Detector(models, DetectorOptions.FromConfig(ccGameCfg)), new RecordingCorrector(),
                delegate { return ccClock; }, new GameDetector(ccGameCfg, new FakeWindowProbe()));
            FakeSelectionAccessor gameSel = new FakeSelectionAccessor("\u043F\u0440\u0438\u0432\u0435\u0442");
            Check(pipeCcGame.CycleSelectionCase(gameSel, fakeHwnd, "steam.exe") == null && gameSel.Reads == 0,
                  "case cycle: a game window is refused", "");
            IntPtr ccPwdHwnd = (IntPtr)0x00088801;
            FakeContextProbe ccCtx = new FakeContextProbe();
            ccCtx.Set(ccPwdHwnd, true, true, true, "ControlType.Edit", "Win32");
            KeyboardPipeline pipeCcPwd = new KeyboardPipeline(ccCfg,
                new Detector(models, DetectorOptions.FromConfig(ccCfg)), new RecordingCorrector(),
                delegate { return ccClock; }, new GameDetector(ccCfg, new FakeWindowProbe()),
                new FakeKeyboardHook(), ccCtx);
            pipeCcPwd.RefreshContextSnapshot(ccPwdHwnd, ccClock);
            FakeSelectionAccessor pwdSel = new FakeSelectionAccessor("\u043F\u0440\u0438\u0432\u0435\u0442");
            Check(pipeCcPwd.CycleSelectionCase(pwdSel, ccPwdHwnd, null) == null && pwdSel.Reads == 0,
                  "case cycle: a password field is refused (UIA gating)", "");

            // (e) ClipboardSelectionAccessor: Ctrl+C / Ctrl+V + FULL clipboard snapshot/restore
            //     (v0.15.1: text and non-text formats), exercised with a fake clipboard and fake
            //     chords (the real clipboard is never touched)
            FakeSelectionClipboard fakeClip = new FakeSelectionClipboard("user clipboard", "original-image");
            fakeClip.SelectionToCopy = "\u043F\u0440\u0438\u0432\u0435\u0442 \u043C\u0438\u0440";
            ClipboardSelectionAccessor fakeAcc = new ClipboardSelectionAccessor(
                new Func<ClipboardBackup>(fakeClip.Capture),
                new Func<ClipboardBackup, bool>(fakeClip.Restore),
                new Func<string>(fakeClip.GetText),
                new Func<string, bool>(fakeClip.SetText),
                new Func<uint>(fakeClip.GetSequence),
                new Action(fakeClip.CopyChord),
                new Action(fakeClip.PasteChord),
                new Action<int>(fakeClip.Sleep));
            string accError;
            string accRead = fakeAcc.Read(out accError);
            CheckEq(accRead, "\u043F\u0440\u0438\u0432\u0435\u0442 \u043C\u0438\u0440", "case accessor: Ctrl+C copies the current selection");
            Check(accError == null && fakeClip.Captures == 1 && fakeClip.Text == "user clipboard" && fakeClip.Image == "original-image",
                  "case accessor: after Read the FULL user clipboard is restored immediately (text + image)",
                  "text=" + Show(fakeClip.Text) + " image=" + Show(fakeClip.Image) + " captures=" + fakeClip.Captures);
            bool accWrite = fakeAcc.Write("\u041F\u0440\u0438\u0432\u0435\u0442 \u041C\u0438\u0440", out accError);
            Check(accWrite && fakeClip.Pasted && fakeClip.PastedText == "\u041F\u0440\u0438\u0432\u0435\u0442 \u041C\u0438\u0440",
                  "case accessor: Write pastes the new text over the selection", Show(fakeClip.PastedText));
            Check(fakeClip.Text == "user clipboard" && fakeClip.Image == "original-image" && fakeClip.Restores == 2,
                  "case accessor: after Write the FULL clipboard is restored (the image is not lost)",
                  "text=" + Show(fakeClip.Text) + " image=" + Show(fakeClip.Image) + " restores=" + fakeClip.Restores);

            // an originally EMPTY clipboard must go back to empty, not keep the copied selection
            FakeSelectionClipboard emptyClip = new FakeSelectionClipboard(null, null);
            emptyClip.SelectionToCopy = "selected text";
            ClipboardSelectionAccessor emptyAcc = new ClipboardSelectionAccessor(
                new Func<ClipboardBackup>(emptyClip.Capture),
                new Func<ClipboardBackup, bool>(emptyClip.Restore),
                new Func<string>(emptyClip.GetText),
                new Func<string, bool>(emptyClip.SetText),
                new Func<uint>(emptyClip.GetSequence),
                new Action(emptyClip.CopyChord),
                new Action(emptyClip.PasteChord),
                new Action<int>(emptyClip.Sleep));
            string emptyRead = emptyAcc.Read(out accError);
            Check(emptyRead == "selected text" && accError == null && emptyClip.Text == null && emptyClip.Image == null,
                  "case accessor: an originally EMPTY clipboard is restored to empty after Read",
                  "text=" + Show(emptyClip.Text) + " image=" + Show(emptyClip.Image));
            bool emptyWrite = emptyAcc.Write("Selected text", out accError);
            Check(emptyWrite && emptyClip.PastedText == "Selected text" && emptyClip.Text == null && emptyClip.Image == null,
                  "case accessor: an originally EMPTY clipboard is restored to empty after Write",
                  "text=" + Show(emptyClip.Text) + " image=" + Show(emptyClip.Image));

            // Ctrl+C copies nothing: Read must return null and still restore what was there before
            FakeSelectionClipboard noCopyClip = new FakeSelectionClipboard("x", "keep-me");
            noCopyClip.SelectionToCopy = null;
            ClipboardSelectionAccessor noCopyAcc = new ClipboardSelectionAccessor(
                new Func<ClipboardBackup>(noCopyClip.Capture),
                new Func<ClipboardBackup, bool>(noCopyClip.Restore),
                new Func<string>(noCopyClip.GetText),
                new Func<string, bool>(noCopyClip.SetText),
                new Func<uint>(noCopyClip.GetSequence),
                new Action(noCopyClip.CopyChord),
                new Action(noCopyClip.PasteChord),
                new Action<int>(noCopyClip.Sleep));
            Check(noCopyAcc.Read(out accError) == null && accError != null && noCopyClip.Text == "x" && noCopyClip.Image == "keep-me",
                  "case accessor: when Ctrl+C copies nothing Read returns null with an error and restores the clipboard", accError);

            // ---- [14/18] game auto-detection ----
            Console.WriteLine();
            Console.WriteLine("[14/18] game auto-detection (fake window probe, no real games)");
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

            // ---- [15/18] hook unload in games + manual pause (fake hook) ----
            Console.WriteLine();
            Console.WriteLine("[15/18] hook unload in games + manual pause (fake hook, a real WH_KEYBOARD_LL is never installed)");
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

            // ---- [16/18] UI Automation context gating ----
            Console.WriteLine();
            Console.WriteLine("[16/18] UI Automation context gating (v0.9, fake probe; the real UIA is never called)");
            Mark("UIA context gating");
            string uiaTempDir = Path.Combine(Path.GetTempPath(), "keyflow-uia-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(uiaTempDir);
                string uiaLog = Path.Combine(uiaTempDir, "uia.log");
                Logger.Init(uiaLog, true);

                // (a) defaults and the production probe chain (constructed, never called for UIA)
                AppConfig uiaDefaults = new AppConfig();
                Check(uiaDefaults.UiaEnabled, "uia: enabled by default", "");
                Check(uiaDefaults.UiaGating == AppConfig.UiaGatingPassword,
                      "uia: default gating is password-only", uiaDefaults.UiaGating);
                Check(uiaDefaults.UiaTimeoutMs == AppConfig.DefaultUiaTimeoutMs,
                      "uia: default timeout is 80 ms", "got " + uiaDefaults.UiaTimeoutMs);
                Check(AppConfig.SchemaVersion == 11, "uia: config schema version is 11 (v0.15)", "got " + AppConfig.SchemaVersion);
                IContextProbe defaultProbe = UiaContext.CreateDefaultProbe(new AppConfig());
                Check(defaultProbe is CachedContextProbe, "uia: the production probe is cached",
                      defaultProbe == null ? "(null)" : defaultProbe.GetType().Name);
                Check(!defaultProbe.Get(IntPtr.Zero).Available,
                      "uia: zero hwnd is unavailable without touching UIA", "");
                Check(!new NullContextProbe().Get((IntPtr)0x1234).Available,
                      "uia: NullContextProbe is always unavailable", "");

                // (b) gating=password: a password field is never buffered/converted, not even manually
                long uiaClock = 20000000;
                AppConfig pwdCfg = new AppConfig();
                pwdCfg.Enabled = true;
                pwdCfg.Mode = AppConfig.ModeActive;
                pwdCfg.LogDecisions = false;
                pwdCfg.UiaGating = AppConfig.UiaGatingPassword;
                IntPtr pwdHwnd = (IntPtr)0x00077701;
                IntPtr editHwnd = (IntPtr)0x00077702;
                IntPtr buttonHwnd = (IntPtr)0x00077703;
                IntPtr unavailableHwnd = (IntPtr)0x00077704;
                FakeContextProbe ctxPwd = new FakeContextProbe();
                ctxPwd.Set(pwdHwnd, true, true, true, "ControlType.Edit", "Win32");
                ctxPwd.Set(editHwnd, true, false, true, "ControlType.Edit", "Win32");
                ctxPwd.Set(buttonHwnd, true, false, false, "ControlType.Button", "Win32");
                ctxPwd.Set(unavailableHwnd, false, false, false, null, null);
                RecordingCorrector recPwd = new RecordingCorrector();
                KeyboardPipeline pipePwd = new KeyboardPipeline(pwdCfg,
                    new Detector(models, DetectorOptions.FromConfig(pwdCfg)), recPwd,
                    delegate { return uiaClock; }, new GameDetector(pwdCfg, new FakeWindowProbe()),
                    new FakeKeyboardHook(), ctxPwd);
                Check(pipePwd.RefreshContextSnapshot(pwdHwnd, uiaClock) && ctxPwd.Calls == 1,
                      "uia: the first timer refresh asks the probe", "calls=" + ctxPwd.Calls);
                Check(pipePwd.ContextSnapshot != null && pipePwd.ContextSnapshot.Available
                      && pipePwd.ContextSnapshot.IsPassword,
                      "uia: the snapshot marks the password field", "");
                FeedLetters(pipePwd, "ghbdtn", "en", pwdHwnd, null);
                Check(pipePwd.CurrentBuffer.Length == 0,
                      "uia password: nothing is buffered", "buffer=" + Show(pipePwd.CurrentBuffer));
                PressVk(pipePwd, Native.VK_SPACE, false, "en", pwdHwnd, null);
                Check(recPwd.Retypes.Count == 0 && pipePwd.Decisions == 0,
                      "uia password: no automatic conversion", "retypes=" + recPwd.Retypes.Count);
                Check(pipePwd.PeekSegment(pwdHwnd, uiaClock) == null,
                      "uia password: the last segment is cleared", "");
                DoubleShiftTap(pipePwd, pwdHwnd, null, uiaClock);
                Check(recPwd.Retypes.Count == 0 && pipePwd.Toggles == 0,
                      "uia password: manual double-shift conversion is blocked too", "");
                Check(pipePwd.ContextBlocks == 1,
                      "uia password: the block is logged once per window, not per key",
                      "blocks=" + pipePwd.ContextBlocks);

                // the same pipeline in a normal editable control still behaves exactly as 0.8.1
                uiaClock += 1000;
                Check(pipePwd.RefreshContextSnapshot(editHwnd, uiaClock),
                      "uia: the snapshot follows the foreground window", "");
                FeedLetters(pipePwd, "ghbdtn", "en", editHwnd, null);
                PressVk(pipePwd, Native.VK_SPACE, false, "en", editHwnd, null);
                CheckPlan(recPwd, 0, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru",
                          "uia password gating: an editable control still converts");
                uiaClock += 1000;
                pipePwd.RefreshContextSnapshot(buttonHwnd, uiaClock);
                FeedLetters(pipePwd, "ghbdtn", "en", buttonHwnd, null);
                PressVk(pipePwd, Native.VK_SPACE, false, "en", buttonHwnd, null);
                CheckPlan(recPwd, 1, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru",
                          "uia password gating ignores editability (only gating=full protects it)");

                // Available=false must be the exact pre-0.9 behavior, even if IsPassword is set
                uiaClock += 1000;
                pipePwd.RefreshContextSnapshot(unavailableHwnd, uiaClock);
                Check(pipePwd.ContextSnapshot != null && !pipePwd.ContextSnapshot.Available,
                      "uia: an unavailable probe result is published as-is", "");
                FeedLetters(pipePwd, "ghbdtn", "en", unavailableHwnd, null);
                PressVk(pipePwd, Native.VK_SPACE, false, "en", unavailableHwnd, null);
                CheckPlan(recPwd, 2, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru",
                          "uia unavailable: pre-0.9 behavior (the word is converted)");

                // an unavailable result with IsPassword=true must not block either
                FakeContextProbe ctxUnavailablePwd = new FakeContextProbe();
                ctxUnavailablePwd.Set(pwdHwnd, false, true, true, "ControlType.Edit", "Win32");
                RecordingCorrector recUnavailablePwd = new RecordingCorrector();
                KeyboardPipeline pipeUnavailablePwd = new KeyboardPipeline(pwdCfg,
                    new Detector(models, DetectorOptions.FromConfig(pwdCfg)), recUnavailablePwd,
                    delegate { return uiaClock; }, new GameDetector(pwdCfg, new FakeWindowProbe()),
                    new FakeKeyboardHook(), ctxUnavailablePwd);
                pipeUnavailablePwd.RefreshContextSnapshot(pwdHwnd, uiaClock);
                FeedLetters(pipeUnavailablePwd, "ghbdtn", "en", pwdHwnd, null);
                PressVk(pipeUnavailablePwd, Native.VK_SPACE, false, "en", pwdHwnd, null);
                CheckPlan(recUnavailablePwd, 0, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru",
                          "uia unavailable (even with IsPassword=true): converts as before");

                // (c) gating=full: non-editable controls are never converted
                long fullClock = 21000000;
                AppConfig fullCfg = pwdCfg.Clone();
                fullCfg.UiaGating = AppConfig.UiaGatingFull;
                FakeContextProbe ctxFull = new FakeContextProbe();
                ctxFull.Set(pwdHwnd, true, true, true, "ControlType.Edit", "Win32");
                ctxFull.Set(editHwnd, true, false, true, "ControlType.Edit", "Win32");
                ctxFull.Set(buttonHwnd, true, false, false, "ControlType.Button", "Win32");
                RecordingCorrector recFull = new RecordingCorrector();
                KeyboardPipeline pipeFull = new KeyboardPipeline(fullCfg,
                    new Detector(models, DetectorOptions.FromConfig(fullCfg)), recFull,
                    delegate { return fullClock; }, new GameDetector(fullCfg, new FakeWindowProbe()),
                    new FakeKeyboardHook(), ctxFull);
                pipeFull.RefreshContextSnapshot(buttonHwnd, fullClock);
                FeedLetters(pipeFull, "ghbdtn", "en", buttonHwnd, null);
                Check(pipeFull.CurrentBuffer.Length == 0,
                      "uia full gating: a non-editable control is not buffered", "");
                PressVk(pipeFull, Native.VK_SPACE, false, "en", buttonHwnd, null);
                Check(recFull.Retypes.Count == 0 && pipeFull.Decisions == 0,
                      "uia full gating: a non-editable control is not converted", "");
                DoubleShiftTap(pipeFull, buttonHwnd, null, fullClock);
                Check(recFull.Retypes.Count == 0 && pipeFull.Toggles == 0,
                      "uia full gating: manual conversion blocked in a non-editable control", "");
                Check(pipeFull.ContextBlocks == 1,
                      "uia full gating: the non-editable block is logged once", "blocks=" + pipeFull.ContextBlocks);
                fullClock += 1000;
                pipeFull.RefreshContextSnapshot(editHwnd, fullClock);
                FeedLetters(pipeFull, "ghbdtn", "en", editHwnd, null);
                PressVk(pipeFull, Native.VK_SPACE, false, "en", editHwnd, null);
                CheckPlan(recFull, 0, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru",
                          "uia full gating: an editable control still converts");
                fullClock += 1000;
                pipeFull.RefreshContextSnapshot(pwdHwnd, fullClock);
                FeedLetters(pipeFull, "ghbdtn", "en", pwdHwnd, null);
                PressVk(pipeFull, Native.VK_SPACE, false, "en", pwdHwnd, null);
                Check(recFull.Retypes.Count == 1 && pipeFull.Decisions == 1,
                      "uia full gating: a password field is still blocked", "retypes=" + recFull.Retypes.Count);

                // (d) master switch off / gating=off: the probe is never called
                long offClock = 22000000;
                AppConfig probeOffCfg = pwdCfg.Clone();
                probeOffCfg.UiaEnabled = false;
                FakeContextProbe ctxProbeOff = new FakeContextProbe();
                ctxProbeOff.Set(pwdHwnd, true, true, true, "ControlType.Edit", "Win32");
                RecordingCorrector recProbeOff = new RecordingCorrector();
                KeyboardPipeline pipeProbeOff = new KeyboardPipeline(probeOffCfg,
                    new Detector(models, DetectorOptions.FromConfig(probeOffCfg)), recProbeOff,
                    delegate { return offClock; }, new GameDetector(probeOffCfg, new FakeWindowProbe()),
                    new FakeKeyboardHook(), ctxProbeOff);
                Check(!pipeProbeOff.RefreshContextSnapshot(pwdHwnd, offClock) && ctxProbeOff.Calls == 0,
                      "uia disabled: the probe is never called", "calls=" + ctxProbeOff.Calls);
                FeedLetters(pipeProbeOff, "ghbdtn", "en", pwdHwnd, null);
                PressVk(pipeProbeOff, Native.VK_SPACE, false, "en", pwdHwnd, null);
                CheckPlan(recProbeOff, 0, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru",
                          "uia disabled: converts exactly as before, even in a password-looking field");
                AppConfig gatingOffCfg = pwdCfg.Clone();
                gatingOffCfg.UiaGating = AppConfig.UiaGatingOff;
                FakeContextProbe ctxGatingOff = new FakeContextProbe();
                ctxGatingOff.Set(pwdHwnd, true, true, true, "ControlType.Edit", "Win32");
                RecordingCorrector recGatingOff = new RecordingCorrector();
                KeyboardPipeline pipeGatingOff = new KeyboardPipeline(gatingOffCfg,
                    new Detector(models, DetectorOptions.FromConfig(gatingOffCfg)), recGatingOff,
                    delegate { return offClock; }, new GameDetector(gatingOffCfg, new FakeWindowProbe()),
                    new FakeKeyboardHook(), ctxGatingOff);
                Check(!pipeGatingOff.RefreshContextSnapshot(pwdHwnd, offClock) && ctxGatingOff.Calls == 0,
                      "uia gating=off: the probe is never called", "calls=" + ctxGatingOff.Calls);
                FeedLetters(pipeGatingOff, "ghbdtn", "en", pwdHwnd, null);
                PressVk(pipeGatingOff, Native.VK_SPACE, false, "en", pwdHwnd, null);
                CheckPlan(recGatingOff, 0, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru",
                          "uia gating=off: behaves exactly as before");

                // (e) the timer refreshes the snapshot ~every 200 ms and reads the cache
                long rateClock = 23000000;
                FakeContextProbe rateProbe = new FakeContextProbe();
                rateProbe.Set(editHwnd, true, false, true, "ControlType.Edit", "Win32");
                KeyboardPipeline pipeRate = new KeyboardPipeline(pwdCfg,
                    new Detector(models, DetectorOptions.FromConfig(pwdCfg)), new RecordingCorrector(),
                    delegate { return rateClock; }, new GameDetector(pwdCfg, new FakeWindowProbe()),
                    new FakeKeyboardHook(), rateProbe);
                Check(pipeRate.RefreshContextSnapshot(editHwnd, rateClock) && rateProbe.Calls == 1,
                      "uia timer: the first refresh probes", "calls=" + rateProbe.Calls);
                Check(!pipeRate.RefreshContextSnapshot(editHwnd, rateClock + 100) && rateProbe.Calls == 1,
                      "uia timer: refreshes are rate-limited to ~200 ms", "calls=" + rateProbe.Calls);
                Check(pipeRate.RefreshContextSnapshot(editHwnd, rateClock + KeyboardPipeline.ContextRefreshMs)
                      && rateProbe.Calls == 2,
                      "uia timer: the next 200 ms window probes again", "calls=" + rateProbe.Calls);
                pipeRate.NotifyFocusChanged();
                Check(pipeRate.ContextSnapshot == null,
                      "uia: a focus change drops the stale snapshot", "");

                long cacheClock = 24000000;
                FakeContextProbe cacheInner = new FakeContextProbe();
                cacheInner.Set(editHwnd, true, false, true, "ControlType.Edit", "Win32");
                cacheInner.Set(pwdHwnd, true, true, true, "ControlType.Edit", "Win32");
                CachedContextProbe cache = new CachedContextProbe(cacheInner,
                    delegate { return cacheClock; }, CachedContextProbe.DefaultTtlMs);
                ContextInfo cacheInfo = cache.Get(editHwnd);
                Check(cacheInner.Calls == 1 && cacheInfo != null && cacheInfo.Available
                      && cacheInfo.IsEditable && !cacheInfo.IsPassword,
                      "uia cache: the first call asks the probe", "calls=" + cacheInner.Calls);
                cache.Get(editHwnd);
                Check(cacheInner.Calls == 1, "uia cache: a second call within 300 ms is cached",
                      "calls=" + cacheInner.Calls);
                cacheClock += 100;
                cache.Get(editHwnd);
                Check(cacheInner.Calls == 1, "uia cache: still cached at +100 ms", "calls=" + cacheInner.Calls);
                cacheClock += CachedContextProbe.DefaultTtlMs;
                cache.Get(editHwnd);
                Check(cacheInner.Calls == 2, "uia cache: the probe is asked again after the TTL",
                      "calls=" + cacheInner.Calls);
                ContextInfo cachePwd = cache.Get(pwdHwnd);
                Check(cacheInner.Calls == 3 && cachePwd.IsPassword,
                      "uia cache: a different window is probed immediately", "calls=" + cacheInner.Calls);
                cache.Get(pwdHwnd);
                Check(cacheInner.Calls == 3, "uia cache: the new window is cached too", "calls=" + cacheInner.Calls);
                cache.Invalidate();
                cache.Get(pwdHwnd);
                Check(cacheInner.Calls == 4, "uia cache: Invalidate() forces a new probe",
                      "calls=" + cacheInner.Calls);

                // (f) the probe is never called while the pipeline is disabled
                AppConfig disabledCfg = pwdCfg.Clone();
                disabledCfg.Enabled = false;
                FakeContextProbe ctxDisabledPipe = new FakeContextProbe();
                KeyboardPipeline pipeDisabled = new KeyboardPipeline(disabledCfg,
                    new Detector(models, DetectorOptions.FromConfig(disabledCfg)), new RecordingCorrector(),
                    delegate { return rateClock; }, new GameDetector(disabledCfg, new FakeWindowProbe()),
                    new FakeKeyboardHook(), ctxDisabledPipe);
                Check(!pipeDisabled.RefreshContextSnapshot(editHwnd, rateClock) && ctxDisabledPipe.Calls == 0,
                      "uia: a disabled pipeline never asks the probe", "calls=" + ctxDisabledPipe.Calls);

                Logger.Flush(); // v0.15: the log is written by a background thread
                string uiaLogText = File.Exists(uiaLog) ? File.ReadAllText(uiaLog, Encoding.UTF8) : "";
                Check(uiaLogText.Contains("uia: conversion blocked (password field)"),
                      "uia: the password block is written to the log once", "");
                Check(uiaLogText.Contains("uia: conversion blocked (non-editable control)"),
                      "uia: the full-gating block is written to the log", "");
                Check(countOccurrences(uiaLogText, "uia: conversion blocked (non-editable control)") == 1,
                      "uia: one log line per window (typing does not flood the log)",
                      "lines=" + countOccurrences(uiaLogText, "uia: conversion blocked (non-editable control)"));
            }
            finally
            {
                Logger.Init(null, true);
                try { if (Directory.Exists(uiaTempDir)) Directory.Delete(uiaTempDir, true); } catch { }
            }

            // ---- [17/18] add word to dictionary (v0.11) ----
            Console.WriteLine();
            Console.WriteLine("[17/18] add word to dictionary: Ctrl+Shift+3 / tray (v0.11, injected selection source)");
            Mark("add word to dictionary");
            string addTempDir = Path.Combine(Path.GetTempPath(), "keyflow-addword-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(addTempDir);
                string addLog = Path.Combine(addTempDir, "add.log");
                Logger.Init(addLog, true);

                // (a) the default hotkey spec
                AppConfig addDefaults = new AppConfig();
                uint addMods, addVk;
                Check(addDefaults.HotkeyAddWord == "Ctrl+Shift+3",
                      "add-word: the default hotkey is Ctrl+Shift+3", addDefaults.HotkeyAddWord);
                Check(HotkeyWindow.ParseHotkey(addDefaults.HotkeyAddWord, out addMods, out addVk)
                      && addMods == (Native.MOD_CONTROL | Native.MOD_SHIFT) && addVk == (uint)'3',
                      "add-word: the hotkey spec parses to Ctrl+Shift+3", "");

                // (b) a selection source is injected: normalize, store, persist, stop converting
                long addClock = 25000000;
                AppConfig addCfg = new AppConfig();
                addCfg.Enabled = true;
                addCfg.Mode = AppConfig.ModeActive;
                addCfg.LogDecisions = false;
                addCfg.LearningEnabled = false;
                Detector addDet = new Detector(models, DetectorOptions.FromConfig(addCfg));
                RecordingCorrector recAdd = new RecordingCorrector();
                KeyboardPipeline pipeAdd = new KeyboardPipeline(addCfg, addDet, recAdd,
                    delegate { return addClock; }, new GameDetector(addCfg, new FakeWindowProbe()));
                List<string> addEvents = new List<string>();
                pipeAdd.WordAddedToDictionary += delegate(string w) { addEvents.Add(w); };

                string added = pipeAdd.AddWordToDictionary(delegate { return "  Kuen  "; }, fakeHwnd);
                CheckEq(added, "kuen", "add-word: the selection is normalized (lower case, trimmed)");
                Check(addCfg.UserWords.Count == 1 && addCfg.UserWords[0] == "kuen",
                      "add-word: the word is stored in userWords", "count=" + addCfg.UserWords.Count);
                Check(addEvents.Count == 1 && addEvents[0] == "kuen",
                      "add-word: WordAddedToDictionary is raised so the tray app saves the config",
                      "events=" + addEvents.Count);
                Check(!addDet.Decide("kuen", "en").Convert,
                      "add-word: the detector blocks the added word immediately", "");
                string addConfigPath = Path.Combine(addTempDir, "config-add.json");
                addCfg.Save(addConfigPath);
                AppConfig addReloaded = AppConfig.Load(addConfigPath);
                Check(addReloaded.UserWords.Count == 1 && addReloaded.UserWords[0] == "kuen",
                      "add-word: userWords persists across save/load", "");
                Logger.Flush(); // v0.15: the log is written by a background thread
                string addLogText = File.Exists(addLog) ? File.ReadAllText(addLog, Encoding.UTF8) : "";
                Check(addLogText.Contains("added to dictionary: 'kuen'"),
                      "add-word: the log line \"added to dictionary: '<word>'\" is written", "");

                FeedLetters(pipeAdd, "kuen", "en", fakeHwnd, null);
                PressVk(pipeAdd, Native.VK_SPACE, false, "en", fakeHwnd, null);
                Check(recAdd.Retypes.Count == 0,
                      "add-word: the pipeline keeps the added word on the next terminator",
                      "retypes=" + recAdd.Retypes.Count);

                // (c) an empty selection and nothing remembered -> no-op with a log
                string nothing = pipeAdd.AddWordToDictionary(delegate { return "   "; }, (IntPtr)0x00099999);
                Check(nothing == null, "add-word: an empty selection (and no last word) is a no-op", "");
                Logger.Flush(); // v0.15: the log is written by a background thread
                addLogText = File.Exists(addLog) ? File.ReadAllText(addLog, Encoding.UTF8) : "";
                Check(addLogText.Contains("nothing to add"), "add-word: the no-op is logged", "");

                // (d) duplicates are not stored twice
                string duplicate = pipeAdd.AddWordToDictionary(delegate { return "KUEN"; }, fakeHwnd);
                Check(duplicate == null && addCfg.UserWords.Count == 1,
                      "add-word: an already protected word is not stored again",
                      "count=" + addCfg.UserWords.Count);

                // (e) fallback: the last completed word when nothing is selected
                long fallbackClock = 26000000;
                AppConfig addFbCfg = new AppConfig();
                addFbCfg.Enabled = true;
                addFbCfg.Mode = AppConfig.ModeActive;
                addFbCfg.LogDecisions = false;
                addFbCfg.LearningEnabled = false;
                Detector addFbDet = new Detector(models, DetectorOptions.FromConfig(addFbCfg));
                RecordingCorrector recFb = new RecordingCorrector();
                KeyboardPipeline pipeFb = new KeyboardPipeline(addFbCfg, addFbDet, recFb,
                    delegate { return fallbackClock; }, new GameDetector(addFbCfg, new FakeWindowProbe()));
                FeedLetters(pipeFb, "ghbdtn", "en", fakeHwnd, null);
                PressVk(pipeFb, Native.VK_SPACE, false, "en", fakeHwnd, null);
                CheckPlan(recFb, 0, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru",
                          "add-word fallback: the word is auto-converted first");
                string fallbackWord = pipeFb.AddWordToDictionary(delegate { return null; }, fakeHwnd);
                CheckEq(fallbackWord, "\u043f\u0440\u0438\u0432\u0435\u0442",
                        "add-word: without a selection the last completed word is added");
                Check(addFbCfg.UserWords.Count == 1 && addFbCfg.UserWords[0] == "\u043f\u0440\u0438\u0432\u0435\u0442",
                      "add-word: the fallback word is stored in userWords", "");
                Check(!addFbDet.Decide("\u043f\u0440\u0438\u0432\u0435\u0442", "ru").Convert,
                      "add-word: the fallback word is protected from conversion", "");

                // (f) monitor mode / disabled pipeline: no Ctrl+C is ever sent, nothing is added
                AppConfig addMonCfg = addCfg.Clone();
                addMonCfg.Mode = AppConfig.ModeMonitor;
                addMonCfg.UserWords.Clear();
                RecordingCorrector recAddMon = new RecordingCorrector();
                KeyboardPipeline pipeAddMon = new KeyboardPipeline(addMonCfg,
                    new Detector(models, DetectorOptions.FromConfig(addMonCfg)), recAddMon,
                    delegate { return addClock; }, new GameDetector(addMonCfg, new FakeWindowProbe()));
                string monWord = pipeAddMon.AddWordToDictionary(delegate { return "ghost"; }, fakeHwnd);
                Check(monWord == null && addMonCfg.UserWords.Count == 0,
                      "add-word: monitor mode refuses (it would have to synthesize Ctrl+C)", "");
                AppConfig addOffCfg = addCfg.Clone();
                addOffCfg.Enabled = false;
                addOffCfg.UserWords.Clear();
                KeyboardPipeline pipeAddOff = new KeyboardPipeline(addOffCfg,
                    new Detector(models, DetectorOptions.FromConfig(addOffCfg)), new RecordingCorrector(),
                    delegate { return addClock; }, new GameDetector(addOffCfg, new FakeWindowProbe()));
                string offWord = pipeAddOff.AddWordToDictionary(delegate { return "ghost"; }, fakeHwnd);
                Check(offWord == null && addOffCfg.UserWords.Count == 0,
                      "add-word: a disabled pipeline adds nothing", "");
            }
            finally
            {
                Logger.Init(null, true);
                try { if (Directory.Exists(addTempDir)) Directory.Delete(addTempDir, true); } catch { }
            }

            // ---- [18/18] substitutions: word triggers -> templates (v0.12) ----
            Console.WriteLine();
            Console.WriteLine("[18/18] substitutions: word triggers -> templates (v0.12, pure module + simulated key events)");
            Mark("substitutions");

            // (a) the pure Substitutions module
            List<SubstitutionRule> subRules = new List<SubstitutionRule>();
            subRules.Add(new SubstitutionRule("\u0430\u0434\u0440\u0435\u0441", "\u041C\u043E\u0441\u043A\u0432\u0430, \u0443\u043B. \u041B\u0435\u043D\u0438\u043D\u0430, 1", true));
            subRules.Add(new SubstitutionRule("sig", "line1\nline2", true));
            subRules.Add(new SubstitutionRule("off", "X", false));
            CheckEq(Substitutions.FindMatch(subRules, "\u0430\u0434\u0440\u0435\u0441").Trigger, "\u0430\u0434\u0440\u0435\u0441", "substitutions: exact trigger match");
            Check(Substitutions.FindMatch(subRules, "\u0410\u0414\u0420\u0415\u0421") != null, "substitutions: case-insensitive fallback match", "");
            Check(Substitutions.FindMatch(subRules, "off") == null, "substitutions: disabled rules are skipped", "");
            Check(Substitutions.FindMatch(subRules, "nope") == null, "substitutions: an unknown word matches nothing", "");
            Check(Substitutions.FindMatch(null, "\u0430\u0434\u0440\u0435\u0441") == null && Substitutions.FindMatch(subRules, "") == null,
                  "substitutions: null/empty inputs never match", "");
            List<SubstitutionRule> exactRules = new List<SubstitutionRule>();
            exactRules.Add(new SubstitutionRule("iOS", "EXACT", true));
            exactRules.Add(new SubstitutionRule("ios", "LOWER", true));
            CheckEq(Substitutions.FindMatch(exactRules, "iOS").Replacement, "EXACT",
                    "substitutions: the case-sensitive match wins over the case-insensitive one");
            CheckEq(Substitutions.FindMatch(exactRules, "IOS").Replacement, "EXACT",
                    "substitutions: the first case-insensitive rule wins for other spellings");

            SubstitutionResult subR1 = Substitutions.Apply(subRules[0], "|");
            CheckEq(subR1.Text, "\u041C\u043E\u0441\u043A\u0432\u0430, \u0443\u043B. \u041B\u0435\u043D\u0438\u043D\u0430, 1", "substitutions: no marker -> text unchanged");
            Check(subR1.CursorBack == 0 && !subR1.HasCursor, "substitutions: no marker -> no caret back-off", "");
            SubstitutionResult subR2 = Substitutions.Apply(new SubstitutionRule("x", "Hello, |!", true), "|");
            CheckEq(subR2.Text, "Hello, !", "substitutions: the caret marker is removed");
            Check(subR2.HasCursor && subR2.CursorBack == 1, "substitutions: caret moved before the tail",
                  "back=" + subR2.CursorBack);
            SubstitutionResult subR3 = Substitutions.Apply(new SubstitutionRule("x", "a|b\nc", true), "|");
            CheckEq(subR3.Text, "ab\nc", "substitutions: multi-line template keeps the newline");
            Check(subR3.CursorBack == 3, "substitutions: the caret back-off counts the newline",
                  "back=" + subR3.CursorBack);
            SubstitutionResult subR4 = Substitutions.Apply(new SubstitutionRule("x", "a^b", true), "^");
            CheckEq(subR4.Text, "ab", "substitutions: a custom marker character works");
            Check(Substitutions.NormalizeMarker("") == "|" && Substitutions.NormalizeMarker("marker") == "m"
                  && Substitutions.NormalizeMarker(null) == "|",
                  "substitutions: the marker is normalized to one character (default |)", "");

            List<SubstitutionRule> parsedRules = Substitutions.ParseLines(
                "addr = Moscow\r\n!bad = x\r\nsig = line1\\nline2\r\n# comment line\r\n");
            Check(parsedRules.Count == 3, "substitutions: ParseLines reads three rules", "count=" + parsedRules.Count);
            Check(parsedRules.Count == 3 && parsedRules[0].Trigger == "addr" && parsedRules[0].Replacement == "Moscow"
                  && parsedRules[0].Enabled,
                  "substitutions: ParseLines 'trigger = replacement'", "");
            Check(parsedRules.Count == 3 && !parsedRules[1].Enabled && parsedRules[1].Trigger == "bad",
                  "substitutions: a leading '!' disables a rule", "");
            Check(parsedRules.Count == 3 && parsedRules[2].Replacement == "line1\nline2",
                  "substitutions: the \\n escape is decoded by ParseLines", "");
            string subFormatted = Substitutions.FormatLines(parsedRules);
            List<SubstitutionRule> subReparsed = Substitutions.ParseLines(subFormatted);
            Check(subReparsed.Count == 3 && subReparsed[2].Replacement == "line1\nline2"
                  && !subReparsed[1].Enabled && subReparsed[0].Replacement == "Moscow",
                  "substitutions: FormatLines/ParseLines roundtrip", subFormatted);
            List<SubstitutionRule> rawSubRules = new List<SubstitutionRule>();
            rawSubRules.Add(new SubstitutionRule("  addr  ", "X", true));
            rawSubRules.Add(new SubstitutionRule("addr", "Y", true));
            rawSubRules.Add(new SubstitutionRule("", "Z", true));
            rawSubRules.Add(null);
            List<SubstitutionRule> normalizedSubRules = Substitutions.NormalizeRules(rawSubRules);
            Check(normalizedSubRules.Count == 1 && normalizedSubRules[0].Trigger == "addr"
                  && normalizedSubRules[0].Replacement == "X",
                  "substitutions: NormalizeRules trims, drops empties and duplicates",
                  "count=" + normalizedSubRules.Count);

            // (b) pipeline: a matched trigger replaces the word, no layout conversion
            string subTempDir = Path.Combine(Path.GetTempPath(), "keyflow-subst-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(subTempDir);
                string subLog = Path.Combine(subTempDir, "subst.log");
                Logger.Init(subLog, true);
                long subClock = 31000000;
                AppConfig subCfg = new AppConfig();
                subCfg.Enabled = true;
                subCfg.Mode = AppConfig.ModeActive;
                subCfg.LogDecisions = true;
                subCfg.LearningEnabled = false;
                subCfg.SubstitutionRules.Add(new SubstitutionRule("\u0430\u0434\u0440\u0435\u0441", "\u041C\u043E\u0441\u043A\u0432\u0430, \u0443\u043B. \u041B\u0435\u043D\u0438\u043D\u0430, 1", true));
                subCfg.SubstitutionRules.Add(new SubstitutionRule("sig", "line1\nline2", true));
                subCfg.SubstitutionRules.Add(new SubstitutionRule("hello", "Hello, |!", true));
                Detector subDet = new Detector(models, DetectorOptions.FromConfig(subCfg));
                RecordingCorrector recSub = new RecordingCorrector();
                KeyboardPipeline pipeSub = new KeyboardPipeline(subCfg, subDet, recSub,
                    delegate { return subClock; }, new GameDetector(subCfg, new FakeWindowProbe()));
                FeedChars(pipeSub, "\u0430\u0434\u0440\u0435\u0441", "ru", fakeHwnd, null);
                PressVk(pipeSub, Native.VK_SPACE, false, "ru", fakeHwnd, null);
                Check(recSub.Substitutes.Count == 1, "substitutions: a simple trigger fires on the terminator",
                      "substitutes=" + recSub.Substitutes.Count);
                CheckEq(recSub.Substitutes[0], "5|\u041C\u043E\u0441\u043A\u0432\u0430, \u0443\u043B. \u041B\u0435\u043D\u0438\u043D\u0430, 1|0", "substitutions: backspaces=trigger length, no caret move");
                Check(recSub.Retypes.Count == 0, "substitutions: no layout retype for a matched trigger", "");
                Check(pipeSub.SubstitutionsApplied == 1, "substitutions: SubstitutionsApplied counter",
                      "got " + pipeSub.SubstitutionsApplied);
                Check(pipeSub.PeekSegment(fakeHwnd, subClock) == null,
                      "substitutions: the template is not remembered as a layout segment", "");
                FeedChars(pipeSub, "sig", "en", fakeHwnd, null);
                PressVk(pipeSub, Native.VK_SPACE, false, "en", fakeHwnd, null);
                Check(recSub.Substitutes.Count == 2 && recSub.Substitutes[1] == "3|line1\nline2|0",
                      "substitutions: a multi-line template is typed as one replacement",
                      recSub.Substitutes.Count > 1 ? recSub.Substitutes[1] : "(none)");
                FeedChars(pipeSub, "hello", "en", fakeHwnd, null);
                PressVk(pipeSub, Native.VK_SPACE, false, "en", fakeHwnd, null);
                Check(recSub.Substitutes.Count == 3 && recSub.Substitutes[2] == "5|Hello, !|1",
                      "substitutions: the cursor marker keeps the caret before the tail",
                      recSub.Substitutes.Count > 2 ? recSub.Substitutes[2] : "(none)");

                // (c) a punctuation terminator is not swallowed by the substitution
                RecordingCorrector recSubPunct = new RecordingCorrector();
                AppConfig subPunctCfg = subCfg.Clone();
                subPunctCfg.SubstitutionRules.Clear();
                subPunctCfg.SubstitutionRules.Add(new SubstitutionRule("sig", "SIGNATURE", true));
                KeyboardPipeline pipeSubPunct = new KeyboardPipeline(subPunctCfg,
                    new Detector(models, DetectorOptions.FromConfig(subPunctCfg)), recSubPunct,
                    delegate { return subClock; }, new GameDetector(subPunctCfg, new FakeWindowProbe()));
                FeedChars(pipeSubPunct, "sig", "en", fakeHwnd, null);
                bool subSuppressed = pipeSubPunct.HandleKeyDown(Native.VK_OEM_PERIOD, false, false, "en", fakeHwnd, false, null);
                Check(!subSuppressed, "substitutions: the punctuation keystroke still reaches the application", "");
                Check(recSubPunct.Substitutes.Count == 1 && recSubPunct.Substitutes[0] == "3|SIGNATURE|0",
                      "substitutions: the word is replaced before the punctuation arrives", "");

                // (d) disabled rule / global switch -> the usual layout conversion happens
                AppConfig subDisabledCfg = subCfg.Clone();
                subDisabledCfg.SubstitutionRules.Clear();
                subDisabledCfg.SubstitutionRules.Add(new SubstitutionRule("ghbdtn", "TEMPLATE", false));
                RecordingCorrector recSubDisabled = new RecordingCorrector();
                KeyboardPipeline pipeSubDisabled = new KeyboardPipeline(subDisabledCfg,
                    new Detector(models, DetectorOptions.FromConfig(subDisabledCfg)), recSubDisabled,
                    delegate { return subClock; }, new GameDetector(subDisabledCfg, new FakeWindowProbe()));
                FeedLetters(pipeSubDisabled, "ghbdtn", "en", fakeHwnd, null);
                PressVk(pipeSubDisabled, Native.VK_SPACE, false, "en", fakeHwnd, null);
                Check(recSubDisabled.Substitutes.Count == 0, "substitutions: a disabled rule does not fire", "");
                CheckPlan(recSubDisabled, 0, 6, "\u043F\u0440\u0438\u0432\u0435\u0442", "ru",
                          "substitutions: a disabled rule falls back to the layout conversion");
                AppConfig subGlobalOffCfg = subCfg.Clone();
                subGlobalOffCfg.SubstitutionsEnabled = false;
                subGlobalOffCfg.SubstitutionRules.Clear();
                subGlobalOffCfg.SubstitutionRules.Add(new SubstitutionRule("ghbdtn", "TEMPLATE", true));
                RecordingCorrector recSubGlobalOff = new RecordingCorrector();
                KeyboardPipeline pipeSubGlobalOff = new KeyboardPipeline(subGlobalOffCfg,
                    new Detector(models, DetectorOptions.FromConfig(subGlobalOffCfg)), recSubGlobalOff,
                    delegate { return subClock; }, new GameDetector(subGlobalOffCfg, new FakeWindowProbe()));
                FeedLetters(pipeSubGlobalOff, "ghbdtn", "en", fakeHwnd, null);
                PressVk(pipeSubGlobalOff, Native.VK_SPACE, false, "en", fakeHwnd, null);
                Check(recSubGlobalOff.Substitutes.Count == 0, "substitutions: substitutionsEnabled=false disables everything", "");
                CheckPlan(recSubGlobalOff, 0, 6, "\u043F\u0440\u0438\u0432\u0435\u0442", "ru",
                          "substitutions: global switch off -> the layout conversion still works");

                // (e) ORDER: an explicit template wins over the layout conversion
                AppConfig subConflictCfg = subCfg.Clone();
                subConflictCfg.SubstitutionRules.Clear();
                subConflictCfg.SubstitutionRules.Add(new SubstitutionRule("ghbdtn", "TEMPLATE", true));
                RecordingCorrector recSubConflict = new RecordingCorrector();
                KeyboardPipeline pipeSubConflict = new KeyboardPipeline(subConflictCfg,
                    new Detector(models, DetectorOptions.FromConfig(subConflictCfg)), recSubConflict,
                    delegate { return subClock; }, new GameDetector(subConflictCfg, new FakeWindowProbe()));
                FeedLetters(pipeSubConflict, "ghbdtn", "en", fakeHwnd, null);
                PressVk(pipeSubConflict, Native.VK_SPACE, false, "en", fakeHwnd, null);
                Check(recSubConflict.Substitutes.Count == 1 && recSubConflict.Substitutes[0] == "6|TEMPLATE|0",
                      "substitutions: order -- substitution first, layout conversion never runs",
                      recSubConflict.Substitutes.Count > 0 ? recSubConflict.Substitutes[0] : "(none)");
                Check(recSubConflict.Retypes.Count == 0 && pipeSubConflict.Decisions == 0,
                      "substitutions: a matched template skips the detector entirely",
                      "retypes=" + recSubConflict.Retypes.Count + " decisions=" + pipeSubConflict.Decisions);

                // (f) monitor mode: only a log line
                AppConfig subMonCfg = subCfg.Clone();
                subMonCfg.Mode = AppConfig.ModeMonitor;
                RecordingCorrector recSubMon = new RecordingCorrector();
                KeyboardPipeline pipeSubMon = new KeyboardPipeline(subMonCfg,
                    new Detector(models, DetectorOptions.FromConfig(subMonCfg)), recSubMon,
                    delegate { return subClock; }, new GameDetector(subMonCfg, new FakeWindowProbe()));
                FeedChars(pipeSubMon, "\u0430\u0434\u0440\u0435\u0441", "ru", fakeHwnd, null);
                PressVk(pipeSubMon, Native.VK_SPACE, false, "ru", fakeHwnd, null);
                Check(recSubMon.Substitutes.Count == 0, "substitutions: monitor mode never synthesizes input", "");

                // (g) password fields are gated exactly like auto-conversion
                IntPtr subPwdHwnd = (IntPtr)0x00088802;
                FakeContextProbe subCtx = new FakeContextProbe();
                subCtx.Set(subPwdHwnd, true, true, true, "ControlType.Edit", "Win32");
                RecordingCorrector recSubPwd = new RecordingCorrector();
                KeyboardPipeline pipeSubPwd = new KeyboardPipeline(subCfg,
                    new Detector(models, DetectorOptions.FromConfig(subCfg)), recSubPwd,
                    delegate { return subClock; }, new GameDetector(subCfg, new FakeWindowProbe()),
                    new FakeKeyboardHook(), subCtx);
                pipeSubPwd.RefreshContextSnapshot(subPwdHwnd, subClock);
                FeedChars(pipeSubPwd, "\u0430\u0434\u0440\u0435\u0441", "ru", subPwdHwnd, null);
                PressVk(pipeSubPwd, Native.VK_SPACE, false, "ru", subPwdHwnd, null);
                Check(recSubPwd.Substitutes.Count == 0, "substitutions: a password field is never substituted", "");

                // (h) a custom marker character from the config
                AppConfig subMarkerCfg = subCfg.Clone();
                subMarkerCfg.SubstitutionMarker = "^";
                subMarkerCfg.SubstitutionRules.Clear();
                subMarkerCfg.SubstitutionRules.Add(new SubstitutionRule("mail", "a^b", true));
                RecordingCorrector recSubMarker = new RecordingCorrector();
                KeyboardPipeline pipeSubMarker = new KeyboardPipeline(subMarkerCfg,
                    new Detector(models, DetectorOptions.FromConfig(subMarkerCfg)), recSubMarker,
                    delegate { return subClock; }, new GameDetector(subMarkerCfg, new FakeWindowProbe()));
                FeedLetters(pipeSubMarker, "mail", "en", fakeHwnd, null);
                PressVk(pipeSubMarker, Native.VK_SPACE, false, "en", fakeHwnd, null);
                Check(recSubMarker.Substitutes.Count == 1 && recSubMarker.Substitutes[0] == "4|ab|1",
                      "substitutions: substitutionMarker from the config is honoured", "");

                // (i) persistence
                string subConfigPath = Path.Combine(subTempDir, "config-subst.json");
                subCfg.Save(subConfigPath);
                AppConfig subReloaded = AppConfig.Load(subConfigPath);
                Check(subReloaded.SubstitutionRules.Count == 3
                      && subReloaded.SubstitutionRules[0].Trigger == "\u0430\u0434\u0440\u0435\u0441"
                      && subReloaded.SubstitutionRules[0].Replacement == "\u041C\u043E\u0441\u043A\u0432\u0430, \u0443\u043B. \u041B\u0435\u043D\u0438\u043D\u0430, 1"
                      && subReloaded.SubstitutionRules[2].Replacement == "Hello, |!",
                      "substitutions: rules persist in config.json",
                      "count=" + subReloaded.SubstitutionRules.Count);

                Logger.Flush(); // v0.15: the log is written by a background thread
                string subLogText = File.Exists(subLog) ? File.ReadAllText(subLog, Encoding.UTF8) : "";
                Check(subLogText.Contains("action=substitute"), "substitutions: the applied substitution is logged", "");
                Check(subLogText.Contains("action=would-substitute"), "substitutions: monitor mode logs would-substitute", "");
            }
            finally
            {
                Logger.Init(null, true);
                try { if (Directory.Exists(subTempDir)) Directory.Delete(subTempDir, true); } catch { }
            }

            // ---- [19/19] v0.15/0.15.1: robustness, privacy and performance fixes ---------------
            Console.WriteLine();
            Console.WriteLine("[19/19] v0.15/0.15.1: CapsLock, TLD, yo, O(1) dictionary, layouts, log, UI, UIA; full clipboard in Ctrl+Shift+4, weak index keys");
            Mark("v0.15/0.15.1 fixes");

            // (a) CapsLock: IsToggled must use GetKeyState's toggle bit, not GetAsyncKeyState's 'pressed since last call' bit
            bool toggleBit = (Native.GetKeyState(Native.VK_CAPITAL) & 0x0001) != 0;
            Check(Native.IsToggled(Native.VK_CAPITAL) == toggleBit,
                  "caps: Native.IsToggled(VK_CAPITAL) returns the GetKeyState toggle bit", "");

            // (b) LangModel: a yo spelling that is not in the word list falls back to its ye spelling (no OOV penalty)
            double yoScore = models.Ru.ScoreRun("\u043e\u0431\u044a\u0451\u043c", true, -1.0);
            double yeP;
            bool hasYe = models.Ru.WordLog10.TryGetValue("\u043e\u0431\u044a\u0435\u043c", out yeP);
            Check(hasYe && Math.Abs(yoScore - yeP) < 1e-6,
                  "yo scoring: \"\u043e\u0431\u044a\u0451\u043c\" (absent list) uses the dictionary score of \"\u043e\u0431\u044a\u0435\u043c\", not ngram+OOV",
                  "yoScore=" + yoScore + " yeWordLog=" + (hasYe ? yeP.ToString() : "n/a"));
            double yoExact = models.Ru.ScoreRun("\u0432\u0441\u0451", true, -1.0);
            double yoP;
            models.Ru.WordLog10.TryGetValue("\u0432\u0441\u0451", out yoP);
            Check(Math.Abs(yoExact - yoP) < 1e-6, "yo scoring: an exact yo dictionary entry still wins", "");
            AppConfig yoCfg = new AppConfig();
            Detector yoDet = new Detector(models, DetectorOptions.FromConfig(yoCfg));
            Check(yoDet.IsKnownWord("\u043e\u0431\u044a\u0451\u043c", "ru"), "yo scoring: IsKnownWord folds yo to ye (already true in 0.14)", "");

            // (c) WordDictionary: O(1) lookup through the cached index; the list stays live
            List<string> idxWords = new List<string>();
            idxWords.Add("swift");
            Check(WordDictionary.ContainsStem(idxWords, "swifts"), "index: stem match works through the index (swift -> swifts)", "");
            int idxAfterFirst = WordDictionary.CachedIndexCount;
            Check(WordDictionary.ContainsStem(idxWords, "swifts") && WordDictionary.ContainsStem(idxWords, "swiftly") == false,
                  "index: repeated lookups keep the same semantics", "");
            Check(WordDictionary.CachedIndexCount == idxAfterFirst, "index: the per-list index is reused (no rebuild per lookup)", "");
            idxWords.Add("hello");
            Check(WordDictionary.ContainsStem(idxWords, "hellos"), "index: an appended word is visible at once (Count invalidation)", "");
            idxWords[idxWords.Count - 1] = "world";
            Check(WordDictionary.ContainsStem(idxWords, "worlds") && !WordDictionary.ContainsStem(idxWords, "hellos")
                  && WordDictionary.ContainsStem(idxWords, "swifts"),
                  "index: replacing the last entry invalidates the index (worlds yes, hellos no, swifts yes)", "");
            List<string> bigWords = new List<string>();
            for (int bi = 0; bi < 7000; bi++) bigWords.Add("word" + bi);
            Check(WordDictionary.ContainsStem(bigWords, "word6999x"), "index: 7000-entry dictionary builds and matches", "");
            System.Diagnostics.Stopwatch idxWatch = System.Diagnostics.Stopwatch.StartNew();
            int idxOk = 0;
            for (int bi = 0; bi < 2000; bi++)
                if (WordDictionary.ContainsStem(bigWords, "word" + ((bi * 37) % 7000) + "x")) idxOk++;
            idxWatch.Stop();
            Check(idxOk == 2000 && idxWatch.ElapsedMilliseconds < 2000,
                  "index: 2000 stem lookups in a 7000-word list are fast (O(1))",
                  "ok=" + idxOk + " ms=" + idxWatch.ElapsedMilliseconds);
            Check(!WordDictionary.ContainsStem(bigWords, "word123xy"), "index: the one-letter prefix tolerance is still exact", "");
            Check(WordDictionary.Contains(bigWords, "WORD42") && !WordDictionary.Contains(bigWords, "word42x"),
                  "index: exact Contains still normalizes and is case-insensitive", "");

            // v0.15.1: the cache uses WEAK keys -- a replaced list must not stay alive forever
            WeakReference weakIndexKey = SeedWeakIndexKey();
            for (int g = 0; g < 4 && weakIndexKey.IsAlive; g++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }
            Check(!weakIndexKey.IsAlive,
                  "index: the cache uses weak keys (a list that is no longer referenced is collected)",
                  weakIndexKey.IsAlive ? "the List<string> is still alive after GC" : "");

            // (d) LayoutMap: the conversion target is chosen from the installed layouts
            string[] enUk = new string[] { LayoutMap.En, LayoutMap.Uk };
            CheckEq(LayoutMap.ChooseOther(LayoutMap.En, enUk), LayoutMap.Uk, "layouts: EN+UK (no RU): EN converts to UK");
            CheckEq(LayoutMap.ChooseOther(LayoutMap.Ru, enUk), LayoutMap.En, "layouts: EN+UK installed: RU converts to EN");
            CheckEq(LayoutMap.ChooseOther(LayoutMap.En, new string[] { LayoutMap.En, LayoutMap.Ru }), LayoutMap.Ru, "layouts: EN+RU: EN converts to RU");
            CheckEq(LayoutMap.ChooseOther(LayoutMap.En, new string[] { LayoutMap.Ru, LayoutMap.Uk, LayoutMap.En }), LayoutMap.Ru, "layouts: RU is preferred over UK when both are installed");
            CheckEq(LayoutMap.ChooseOther(LayoutMap.Uk, new string[] { LayoutMap.Ru, LayoutMap.Uk }), LayoutMap.Ru, "layouts: UK with RU but no EN converts to RU");
            CheckEq(LayoutMap.ChooseOther(LayoutMap.En, new string[] { LayoutMap.En }), LayoutMap.Ru, "layouts: single installed layout falls back to the historical mapping");
            CheckEq(LayoutMap.ChooseOther(LayoutMap.En, new string[0]), LayoutMap.Ru, "layouts: empty layout list falls back to the historical mapping");
            CheckEq(LayoutMap.ChooseOther(LayoutMap.Unknown, enUk), LayoutMap.Unknown, "layouts: unknown layout has no other layout");
            LayoutMap.SetInstalledLayoutsForTest(enUk);
            CheckEq(LayoutMap.Other(LayoutMap.En), LayoutMap.Uk, "layouts: Other(EN) returns UK when only EN+UK are installed");
            CheckEq(LayoutMap.Other(LayoutMap.Uk), LayoutMap.En, "layouts: Other(UK) returns EN");
            LayoutMap.SetInstalledLayoutsForTest(new string[] { LayoutMap.En, LayoutMap.Ru });
            CheckEq(LayoutMap.Other(LayoutMap.En), LayoutMap.Ru, "layouts: Other(EN) is RU again with the pinned EN+RU list");
            long mono1 = CachedContextProbe.MonotonicMs();
            System.Threading.Thread.Sleep(2);
            long mono2 = CachedContextProbe.MonotonicMs();
            Check(mono2 >= mono1 && mono1 > 0, "clock: the UIA cache clock is monotonic milliseconds (Stopwatch based)", "");

            // (e) Logger: asynchronous queue, Flush, path switch and redaction
            string logTempDir = Path.Combine(Path.GetTempPath(), "keyflow-selftest-log-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(logTempDir);
            try
            {
                string logA = Path.Combine(logTempDir, "a.log");
                string logB = Path.Combine(logTempDir, "b.log");
                Logger.RedactText = false;
                Logger.Init(logA, true);
                Logger.Write("active typed=\"secretword\" diff=1,23 reason=confident action=keep");
                Logger.Flush();
                string aText = File.Exists(logA) ? File.ReadAllText(logA, Encoding.UTF8) : "";
                Check(aText.Contains("typed=\"secretword\"") && aText.Contains("reason=confident"),
                      "logger: a queued line is on disk after Flush()", "");
                Logger.Write("line-before-switch");
                Logger.Init(logB, true);
                aText = File.Exists(logA) ? File.ReadAllText(logA, Encoding.UTF8) : "";
                Check(aText.Contains("line-before-switch"), "logger: Init(newPath) drains pending lines to the old path", "");
                Logger.Write("b-line");
                Logger.Flush();
                string bText = File.Exists(logB) ? File.ReadAllText(logB, Encoding.UTF8) : "";
                Check(bText.Contains("b-line") && !bText.Contains("line-before-switch"), "logger: writes go to the new path after Init", "");
                Logger.RedactText = true;
                Logger.Write("active typed=\"secretword\" diff=1,23 reason=confident action=keep");
                Logger.Flush();
                bText = File.ReadAllText(logB, Encoding.UTF8);
                Check(!bText.Contains("secretword") && bText.Contains("<redacted:10>") && bText.Contains("typed=\"<redacted:10>\"")
                      && bText.Contains("reason=confident") && bText.Contains("action=keep"),
                      "logger: redactText hides quoted words but keeps metadata (diff/reason/action)", "");
                Logger.RedactText = false;
                System.Diagnostics.Stopwatch logWatch = System.Diagnostics.Stopwatch.StartNew();
                for (int li = 0; li < 5000; li++) Logger.Write("queued line " + li + " payload-xxxxxxxxxxxxxxxxxxxxxxxxxxxx");
                logWatch.Stop();
                Check(logWatch.ElapsedMilliseconds < 1500, "logger: 5000 enqueues return quickly (file I/O is on the worker thread)",
                      "ms=" + logWatch.ElapsedMilliseconds);
                Logger.Flush();
            }
            finally
            {
                Logger.RedactText = false;
                Logger.Init(null, true);
                try { if (Directory.Exists(logTempDir)) Directory.Delete(logTempDir, true); } catch { }
            }

            // (f) UI dispatcher: post-hook work (config save + balloon) is queued, never executed in the hook
            long asyncClock = 52000000;
            AppConfig asyncCfg = new AppConfig();
            asyncCfg.Enabled = true;
            asyncCfg.Mode = AppConfig.ModeActive;
            asyncCfg.LogDecisions = false;
            asyncCfg.LearningEnabled = true;
            Detector asyncDet = new Detector(models, DetectorOptions.FromConfig(asyncCfg));
            RecordingCorrector recAsync = new RecordingCorrector();
            KeyboardPipeline pipeAsync = new KeyboardPipeline(asyncCfg, asyncDet, recAsync,
                delegate { return asyncClock; }, new GameDetector(asyncCfg, new FakeWindowProbe()), new FakeKeyboardHook());
            List<Action> queuedUi = new List<Action>();
            pipeAsync.SetUiDispatcher(delegate(Action action) { queuedUi.Add(action); });
            List<string> asyncLearned = new List<string>();
            pipeAsync.WordLearned += delegate(string w) { asyncLearned.Add(w); };
            FeedLetters(pipeAsync, "ghbdtn", "en", fakeHwnd, null);
            PressVk(pipeAsync, Native.VK_SPACE, false, "en", fakeHwnd, null);
            CheckPlan(recAsync, 0, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru", "dispatcher: the auto-correction still happens on space");
            asyncClock += 500;
            DoubleShiftTap(pipeAsync, fakeHwnd, null, asyncClock);
            Check(asyncCfg.LearnedWords.Count == 1 && asyncCfg.LearnedWords[0] == "ghbdtn", "dispatcher: the word is learned", "");
            Check(asyncLearned.Count == 0 && queuedUi.Count == 1,
                  "dispatcher: WordLearned is queued, not raised inside the hook",
                  "raised=" + asyncLearned.Count + " queued=" + queuedUi.Count);
            for (int qi = 0; qi < queuedUi.Count; qi++) queuedUi[qi]();
            queuedUi.Clear();
            Check(asyncLearned.Count == 1 && asyncLearned[0] == "ghbdtn", "dispatcher: running the queued action raises WordLearned (tray saves the config there)", "");
            List<string> asyncAdded = new List<string>();
            pipeAsync.WordAddedToDictionary += delegate(string w) { asyncAdded.Add(w); };
            string addedWord = pipeAsync.AddWordToDictionary(delegate { return "\u043a\u0443\u0435\u043d"; }, fakeHwnd);
            Check(addedWord == "\u043a\u0443\u0435\u043d" && asyncAdded.Count == 0 && queuedUi.Count == 1,
                  "dispatcher: AddWordToDictionary queues its WordAdded event too",
                  "word=" + addedWord + " raised=" + asyncAdded.Count + " queued=" + queuedUi.Count);
            for (int qi = 0; qi < queuedUi.Count; qi++) queuedUi[qi]();
            queuedUi.Clear();
            Check(asyncAdded.Count == 1 && asyncAdded[0] == "\u043a\u0443\u0435\u043d", "dispatcher: the queued WordAdded event is delivered once", "");

            // (g) UIA probe disposal: CachedContextProbe forwards Dispose to the MTA worker probe
            AppConfig probeCfg = new AppConfig();
            DisposableFakeContextProbe innerProbe = new DisposableFakeContextProbe();
            CachedContextProbe cachedProbe = new CachedContextProbe(innerProbe, delegate { return 1000L; }, 300);
            KeyboardPipeline probePipe = new KeyboardPipeline(probeCfg, new Detector(models, DetectorOptions.FromConfig(probeCfg)),
                new RecordingCorrector(), delegate { return 1000L; }, new GameDetector(probeCfg, new FakeWindowProbe()),
                new FakeKeyboardHook(), cachedProbe);
            Check(!innerProbe.Disposed, "uia: the probe is alive before disposal", "");
            probePipe.Dispose();
            Check(innerProbe.Disposed, "uia: disposing the pipeline disposes the cached probe and its inner worker", "");

            // (h) config schema v11: redactText default + migration, logDecisions default false
            Dictionary<string, object> v10Dict = Json.AsObject(Json.Parse("{\"version\":10,\"enabled\":true,\"mode\":\"active\",\"logDecisions\":true,\"userWords\":[\"kuen\"]}"));
            AppConfig v11Migrated = AppConfig.FromJsonDict(v10Dict);
            Check(v11Migrated.Version == 11 && v11Migrated.WasMigrated && v11Migrated.RedactText && v11Migrated.LogDecisions
                  && v11Migrated.UserWords.Count == 1 && v11Migrated.Mode == AppConfig.ModeActive,
                  "config v10->v11: redactText defaults to true, explicit logDecisions/userWords/mode are preserved",
                  "ver=" + v11Migrated.Version + " migrated=" + v11Migrated.WasMigrated + " redact=" + v11Migrated.RedactText + " log=" + v11Migrated.LogDecisions);
            Dictionary<string, object> v11Dict = Json.AsObject(Json.Parse("{\"version\":11,\"redactText\":false,\"logDecisions\":false}"));
            AppConfig v11Loaded = AppConfig.FromJsonDict(v11Dict);
            Check(v11Loaded.Version == 11 && !v11Loaded.WasMigrated && !v11Loaded.RedactText,
                  "config v11: an explicit redactText=false is kept and no migration is reported", "");
            AppConfig freshCfg = new AppConfig();
            Check(!freshCfg.LogDecisions && freshCfg.RedactText,
                  "defaults v0.15: new installs have logDecisions=false, redactText=true", "");

            // (i) clipboard: a null/empty text must never clear the clipboard
            Check(!ClipboardHelper.TrySetText(null) && !ClipboardHelper.TrySetText(""),
                  "clipboard: TrySetText(null/empty) is a no-op and never calls Clipboard.Clear", "");

            // ---- [20/20] v0.15.2: the recorded segment always matches the document tail ----
            Console.WriteLine();
            Console.WriteLine("[20/20] v0.15.2: segment tail (spaces after punctuation, repeated spaces, unsafe transitions)");
            Mark("segment consistency");
            long segClock = 12000000;
            AppConfig tailCfg = new AppConfig();
            tailCfg.Enabled = true;
            tailCfg.Mode = AppConfig.ModeActive;
            tailCfg.LogDecisions = false;
            tailCfg.LearningEnabled = false;
            tailCfg.DoubleShiftConvertEnabled = true;
            tailCfg.EvaluateOnPunctuation = true;

            // (a) the reported case: Ctrl+V -> '&' (EN) -> Space -> double Shift.
            // Ctrl+V invalidates the old buffer/segment; '&' starts a new segment, and the
            // following Space MUST be added to its Separator (it used to be forgotten).
            RecordingCorrector recTail = new RecordingCorrector();
            KeyboardPipeline pipeTail = new KeyboardPipeline(tailCfg,
                new Detector(models, DetectorOptions.FromConfig(tailCfg)), recTail,
                delegate { return segClock; }, new GameDetector(tailCfg, new FakeWindowProbe()));
            FeedLetters(pipeTail, "ghbdtn", "en", fakeHwnd, null);
            PressVk(pipeTail, Native.VK_SPACE, false, "en", fakeHwnd, null);
            Check(pipeTail.PeekSegment(fakeHwnd, segClock) != null, "tail: old segment exists before paste", "");
            pipeTail.HandleKeyDown(0x56, false, false, "ru", fakeHwnd, true, null, true, segClock);
            Check(pipeTail.PeekSegment(fakeHwnd, segClock) == null, "tail: Ctrl+V clears the old segment", "");
            int tailBase = recTail.Retypes.Count;
            pipeTail.HandleKeyDown(0x37, true, false, "en", fakeHwnd, false, null, false, segClock); // Shift+7 = '&'
            LastSegmentRecord ampSeg = pipeTail.PeekSegment(fakeHwnd, segClock);
            Check(ampSeg != null && ampSeg.Text == "&" && ampSeg.Separator == "",
                  "tail: lone '&' is remembered without a separator", ampSeg == null ? "(null)" : ampSeg.Text + "/" + ampSeg.Separator);
            PressVk(pipeTail, Native.VK_SPACE, false, "en", fakeHwnd, null);
            LastSegmentRecord ampSpaceSeg = pipeTail.PeekSegment(fakeHwnd, segClock);
            Check(ampSpaceSeg != null && ampSpaceSeg.Separator == " ",
                  "tail: Space after the lone '&' is added to Separator",
                  ampSpaceSeg == null ? "(null)" : "sep=" + Show(ampSpaceSeg.Separator));
            DoubleShiftTap(pipeTail, fakeHwnd, null, segClock);
            CheckPlan(recTail, tailBase, 2, "? ", "ru", "tail: '& ' toggles to '? ' with backspaces=2 (not 1)");
            DoubleShiftTap(pipeTail, fakeHwnd, null, segClock);
            CheckPlan(recTail, tailBase + 1, 2, "& ", "en", "tail: repeat gesture returns '& ' with backspaces=2");
            Check(pipeTail.PeekSegment(fakeHwnd, segClock).Separator == " ",
                  "tail: separator survives a toggle", "");

            // (b) two spaces after an ordinary word: both are counted and re-emitted.
            RecordingCorrector recTwo = new RecordingCorrector();
            KeyboardPipeline pipeTwo = new KeyboardPipeline(tailCfg,
                new Detector(models, DetectorOptions.FromConfig(tailCfg)), recTwo,
                delegate { return segClock; }, new GameDetector(tailCfg, new FakeWindowProbe()));
            FeedLetters(pipeTwo, "hello", "en", fakeHwnd, null);
            PressVk(pipeTwo, Native.VK_SPACE, false, "en", fakeHwnd, null);
            PressVk(pipeTwo, Native.VK_SPACE, false, "en", fakeHwnd, null);
            LastSegmentRecord twoSeg = pipeTwo.PeekSegment(fakeHwnd, segClock);
            Check(twoSeg != null && twoSeg.Separator == "  ", "tail: two Spaces produce Separator='  '",
                  twoSeg == null ? "(null)" : "sep=" + Show(twoSeg.Separator));
            DoubleShiftTap(pipeTwo, fakeHwnd, null, segClock);
            CheckPlan(recTwo, 0, 7, "\u0440\u0443\u0434\u0434\u0449  ", "ru", "tail: word + two Spaces toggles with backspaces=len(word)+2");
            DoubleShiftTap(pipeTwo, fakeHwnd, null, segClock);
            CheckPlan(recTwo, 1, 7, "hello  ", "en", "tail: repeat gesture returns the word and both Spaces");

            // (c) word + punctuation kept on its own, then Space: the punctuation is in Text,
            // so the toggle must remove and restore it together with the word.
            RecordingCorrector recDot = new RecordingCorrector();
            KeyboardPipeline pipeDot = new KeyboardPipeline(tailCfg,
                new Detector(models, DetectorOptions.FromConfig(tailCfg)), recDot,
                delegate { return segClock; }, new GameDetector(tailCfg, new FakeWindowProbe()));
            FeedLetters(pipeDot, "hello", "en", fakeHwnd, null);
            PressVk(pipeDot, Native.VK_OEM_PERIOD, false, "en", fakeHwnd, null);
            LastSegmentRecord dotSeg = pipeDot.PeekSegment(fakeHwnd, segClock);
            Check(dotSeg != null && dotSeg.Text == "hello." && dotSeg.Separator == "",
                  "tail: kept 'hello.' is recorded as one token",
                  dotSeg == null ? "(null)" : dotSeg.Text + "/" + Show(dotSeg.Separator));
            PressVk(pipeDot, Native.VK_SPACE, false, "en", fakeHwnd, null);
            Check(pipeDot.PeekSegment(fakeHwnd, segClock).Separator == " ", "tail: Space extends the dot token", "");
            DoubleShiftTap(pipeDot, fakeHwnd, null, segClock);
            CheckPlan(recDot, 0, 7, "\u0440\u0443\u0434\u0434\u0449\u044e ", "ru", "tail: 'hello. ' toggles whole (period -> RU 'ю'), backspaces=7");
            DoubleShiftTap(pipeDot, fakeHwnd, null, segClock);
            CheckPlan(recDot, 1, 7, "hello. ", "en", "tail: repeat gesture returns 'hello. '");

            // (d) EvaluateOnPunctuation=false: no automatic decision on '.', but the manual
            // gesture still remembers the raw run and its trailing Space.
            AppConfig rawCfg = tailCfg.Clone();
            rawCfg.EvaluateOnPunctuation = false;
            RecordingCorrector recRaw = new RecordingCorrector();
            KeyboardPipeline pipeRaw = new KeyboardPipeline(rawCfg,
                new Detector(models, DetectorOptions.FromConfig(rawCfg)), recRaw,
                delegate { return segClock; }, new GameDetector(rawCfg, new FakeWindowProbe()));
            FeedLetters(pipeRaw, "ghbdtn", "en", fakeHwnd, null);
            PressVk(pipeRaw, Native.VK_OEM_PERIOD, false, "en", fakeHwnd, null);
            Check(recRaw.Retypes.Count == 0, "tail: EvaluateOnPunctuation=false does not evaluate the raw word", "");
            LastSegmentRecord rawSeg = pipeRaw.PeekSegment(fakeHwnd, segClock);
            Check(rawSeg != null && rawSeg.Text == "ghbdtn." && rawSeg.Separator == "",
                  "tail: raw word + punctuation is remembered without evaluation",
                  rawSeg == null ? "(null)" : rawSeg.Text + "/" + Show(rawSeg.Separator));
            PressVk(pipeRaw, Native.VK_SPACE, false, "en", fakeHwnd, null);
            DoubleShiftTap(pipeRaw, fakeHwnd, null, segClock);
            CheckPlan(recRaw, 0, 8, "\u043f\u0440\u0438\u0432\u0435\u0442\u044e ", "ru", "tail: raw 'ghbdtn. ' toggles with backspaces=8 (period -> RU 'ю')");

            // (e) a filled Separator must stop the empty-buffer punctuation-coalescing rule:
            // after '&' + Space, the next '&' is a new token, not '&&' across the gap.
            RecordingCorrector recCoal = new RecordingCorrector();
            KeyboardPipeline pipeCoal = new KeyboardPipeline(tailCfg,
                new Detector(models, DetectorOptions.FromConfig(tailCfg)), recCoal,
                delegate { return segClock; }, new GameDetector(tailCfg, new FakeWindowProbe()));
            pipeCoal.HandleKeyDown(0x37, true, false, "en", fakeHwnd, false, null, false, segClock);
            PressVk(pipeCoal, Native.VK_SPACE, false, "en", fakeHwnd, null);
            pipeCoal.HandleKeyDown(0x37, true, false, "en", fakeHwnd, false, null, false, segClock);
            LastSegmentRecord coalSeg = pipeCoal.PeekSegment(fakeHwnd, segClock);
            Check(coalSeg != null && coalSeg.Text == "&" && coalSeg.Separator == "",
                  "tail: punctuation after '& ' is not glued to the previous token",
                  coalSeg == null ? "(null)" : coalSeg.Text + "/" + Show(coalSeg.Separator));
            DoubleShiftTap(pipeCoal, fakeHwnd, null, segClock);
            CheckPlan(recCoal, 0, 1, "?", "ru", "tail: second '&' toggles alone (backspaces=1, no trailing Space belongs to it)");

            // (f) trailing-space cap: 4 literal Spaces are tracked; the 5th invalidates and
            // the gesture fails closed (it must not erase an unbounded run of spaces).
            RecordingCorrector recCap = new RecordingCorrector();
            KeyboardPipeline pipeCap = new KeyboardPipeline(tailCfg,
                new Detector(models, DetectorOptions.FromConfig(tailCfg)), recCap,
                delegate { return segClock; }, new GameDetector(tailCfg, new FakeWindowProbe()));
            FeedLetters(pipeCap, "hello", "en", fakeHwnd, null);
            PressVk(pipeCap, Native.VK_SPACE, false, "en", fakeHwnd, null);
            PressVk(pipeCap, Native.VK_SPACE, false, "en", fakeHwnd, null);
            PressVk(pipeCap, Native.VK_SPACE, false, "en", fakeHwnd, null);
            PressVk(pipeCap, Native.VK_SPACE, false, "en", fakeHwnd, null);
            LastSegmentRecord capSeg = pipeCap.PeekSegment(fakeHwnd, segClock);
            Check(capSeg != null && capSeg.Separator == "    ", "tail: four Spaces are tracked",
                  capSeg == null ? "(null)" : "sep=" + Show(capSeg.Separator));
            PressVk(pipeCap, Native.VK_SPACE, false, "en", fakeHwnd, null);
            Check(pipeCap.PeekSegment(fakeHwnd, segClock) == null, "tail: the fifth Space invalidates the segment", "");
            DoubleShiftTap(pipeCap, fakeHwnd, null, segClock);
            Check(recCap.Retypes.Count == 0, "tail: over-long separator is a safe no-op", "retypes=" + recCap.Retypes.Count);

            // (g) Enter/Tab are context-changing terminators.  They may still evaluate the
            // current word, but the old snapshot must never be toggleable afterwards.
            RecordingCorrector recEnter = new RecordingCorrector();
            KeyboardPipeline pipeEnter = new KeyboardPipeline(tailCfg,
                new Detector(models, DetectorOptions.FromConfig(tailCfg)), recEnter,
                delegate { return segClock; }, new GameDetector(tailCfg, new FakeWindowProbe()));
            FeedLetters(pipeEnter, "hello", "en", fakeHwnd, null);
            PressVk(pipeEnter, Native.VK_SPACE, false, "en", fakeHwnd, null);
            PressVk(pipeEnter, Native.VK_RETURN, false, "en", fakeHwnd, null);
            Check(pipeEnter.PeekSegment(fakeHwnd, segClock) == null, "tail: Enter after a completed word invalidates it", "");
            DoubleShiftTap(pipeEnter, fakeHwnd, null, segClock);
            Check(recEnter.Retypes.Count == 0, "tail: toggle after Enter is a no-op", "retypes=" + recEnter.Retypes.Count);

            RecordingCorrector recTab = new RecordingCorrector();
            KeyboardPipeline pipeTab = new KeyboardPipeline(tailCfg,
                new Detector(models, DetectorOptions.FromConfig(tailCfg)), recTab,
                delegate { return segClock; }, new GameDetector(tailCfg, new FakeWindowProbe()));
            pipeTab.HandleKeyDown(0x37, true, false, "en", fakeHwnd, false, null, false, segClock);
            PressVk(pipeTab, Native.VK_SPACE, false, "en", fakeHwnd, null);
            PressVk(pipeTab, Native.VK_TAB, false, "en", fakeHwnd, null);
            Check(pipeTab.PeekSegment(fakeHwnd, segClock) == null, "tail: Tab after '& ' invalidates the segment", "");
            DoubleShiftTap(pipeTab, fakeHwnd, null, segClock);
            Check(recTab.Retypes.Count == 0, "tail: toggle after Tab is a no-op", "retypes=" + recTab.Retypes.Count);

            long enterClock = 12001000;
            RecordingCorrector recEnter2 = new RecordingCorrector();
            KeyboardPipeline pipeEnter2 = new KeyboardPipeline(tailCfg,
                new Detector(models, DetectorOptions.FromConfig(tailCfg)), recEnter2,
                delegate { return enterClock; }, new GameDetector(tailCfg, new FakeWindowProbe()));
            FeedLetters(pipeEnter2, "ghbdtn", "en", fakeHwnd, null);
            PressVk(pipeEnter2, Native.VK_RETURN, false, "en", fakeHwnd, null);
            CheckPlan(recEnter2, 0, 6, "\u043f\u0440\u0438\u0432\u0435\u0442", "ru", "tail: Enter still evaluates and converts the buffered word");
            Check(pipeEnter2.PeekSegment(fakeHwnd, enterClock) == null, "tail: Enter with a word invalidates the segment after evaluation", "");
            DoubleShiftTap(pipeEnter2, fakeHwnd, null, enterClock);
            Check(recEnter2.Retypes.Count == 1, "tail: a second gesture after Enter sends nothing", "retypes=" + recEnter2.Retypes.Count);

            // (h) an unmodelled key (numpad, IME, F-key) can edit text behind our back:
            // forget the segment instead of applying an old length to the new document.
            RecordingCorrector recNumpad = new RecordingCorrector();
            KeyboardPipeline pipeNumpad = new KeyboardPipeline(tailCfg,
                new Detector(models, DetectorOptions.FromConfig(tailCfg)), recNumpad,
                delegate { return segClock; }, new GameDetector(tailCfg, new FakeWindowProbe()));
            FeedLetters(pipeNumpad, "hello", "en", fakeHwnd, null);
            PressVk(pipeNumpad, Native.VK_SPACE, false, "en", fakeHwnd, null);
            Check(pipeNumpad.PeekSegment(fakeHwnd, segClock) != null, "tail: segment exists before the numpad key", "");
            pipeNumpad.HandleKeyDown(0x60, false, false, "en", fakeHwnd, false, null, false, segClock); // VK_NUMPAD0
            Check(pipeNumpad.PeekSegment(fakeHwnd, segClock) == null, "tail: numpad/IME/unmodelled key invalidates the segment", "");
            DoubleShiftTap(pipeNumpad, fakeHwnd, null, segClock);
            Check(recNumpad.Retypes.Count == 0, "tail: toggle after an unmodelled key is a no-op", "retypes=" + recNumpad.Retypes.Count);

            // (i) WordBuffer overflow drops the buffer and keeps only a suffix; that suffix
            // must never be recorded as if it were the whole word.
            RecordingCorrector recOverflow = new RecordingCorrector();
            KeyboardPipeline pipeOverflow = new KeyboardPipeline(tailCfg,
                new Detector(models, DetectorOptions.FromConfig(tailCfg)), recOverflow,
                delegate { return segClock; }, new GameDetector(tailCfg, new FakeWindowProbe()));
            FeedLetters(pipeOverflow, "hello", "en", fakeHwnd, null);
            PressVk(pipeOverflow, Native.VK_SPACE, false, "en", fakeHwnd, null);
            FeedLetters(pipeOverflow, new string('a', WordBuffer.MaxLength + 1), "en", fakeHwnd, null);
            Check(pipeOverflow.PeekSegment(fakeHwnd, segClock) == null, "tail: overflow invalidates the old segment immediately", "");
            PressVk(pipeOverflow, Native.VK_SPACE, false, "en", fakeHwnd, null);
            Check(pipeOverflow.PeekSegment(fakeHwnd, segClock) == null, "tail: overflowed word leaves no misleading segment", "");
            DoubleShiftTap(pipeOverflow, fakeHwnd, null, segClock);
            Check(recOverflow.Retypes.Count == 0, "tail: toggle after overflow is a no-op", "retypes=" + recOverflow.Retypes.Count);

            // (j) CaseFix + punctuation: the app types the punctuation; the retype carries
            // only the fixed word, while the segment includes the punctuation that follows.
            RecordingCorrector recStuckP = new RecordingCorrector();
            KeyboardPipeline pipeStuckP = new KeyboardPipeline(tailCfg,
                new Detector(models, DetectorOptions.FromConfig(tailCfg)), recStuckP,
                delegate { return segClock; }, new GameDetector(tailCfg, new FakeWindowProbe()));
            FeedChars(pipeStuckP, "\u0421\u041b\u043e\u0432\u043e", "ru", fakeHwnd, null);
            PressVk(pipeStuckP, Native.VK_OEM_2, false, "ru", fakeHwnd, null); // RU '/' key produces '.'
            CheckPlan(recStuckP, 0, 5, "\u0421\u043b\u043e\u0432\u043e", "ru", "tail: stuck-Shift retype on '.' sends only the fixed word");
            LastSegmentRecord stuckPSeg = pipeStuckP.PeekSegment(fakeHwnd, segClock);
            Check(stuckPSeg != null && stuckPSeg.Text == "\u0421\u043b\u043e\u0432\u043e." && stuckPSeg.Separator == "",
                  "tail: CaseFix+'.' records the whole 'Слово.' token",
                  stuckPSeg == null ? "(null)" : stuckPSeg.Text + "/" + Show(stuckPSeg.Separator));
            PressVk(pipeStuckP, Native.VK_SPACE, false, "ru", fakeHwnd, null);
            DoubleShiftTap(pipeStuckP, fakeHwnd, null, segClock);
            CheckPlan(recStuckP, 1, 7, "Ckjdj/ ", "en", "tail: CaseFix+'.'+Space toggles the full 7-char fragment (RU '.' -> EN '/')");

            // (k) layout changed mid-word, then punctuation: buffer is old-layout text, the
            // symbol is new-layout text.  Preserve it verbatim in Separator, not in Text.
            RecordingCorrector recMix = new RecordingCorrector();
            KeyboardPipeline pipeMix = new KeyboardPipeline(tailCfg,
                new Detector(models, DetectorOptions.FromConfig(tailCfg)), recMix,
                delegate { return segClock; }, new GameDetector(tailCfg, new FakeWindowProbe()));
            FeedLetters(pipeMix, "gh", "en", fakeHwnd, null);
            PressVk(pipeMix, Native.VK_OEM_2, false, "ru", fakeHwnd, null); // punctuation in RU: '.'
            LastSegmentRecord mixSeg = pipeMix.PeekSegment(fakeHwnd, segClock);
            Check(mixSeg != null && mixSeg.Text == "gh" && mixSeg.Separator == ".",
                  "tail: mid-word layout change keeps the trailing '.' outside the converted text",
                  mixSeg == null ? "(null)" : mixSeg.Text + "/" + Show(mixSeg.Separator));
            DoubleShiftTap(pipeMix, fakeHwnd, null, segClock);
            CheckPlan(recMix, 0, 3, "\u043f\u0440.", "ru", "tail: 'gh.' (layout changed mid-word) toggles as 3 chars -> 'пр.'");

            // (l) manager-level safety of AppendSeparator: foreign hwnd, expiry, cap.
            LastSegmentManager appendMgr = new LastSegmentManager();
            appendMgr.TimeoutMs = 1000;
            appendMgr.Record(fakeHwnd, "hello", "en", " ", 1000);
            Check(!appendMgr.AppendSeparator((IntPtr)0x00099999, " ", 1100), "tail: AppendSeparator refuses another window", "");
            Check(appendMgr.Last != null && appendMgr.Last.Separator == " ", "tail: refused append leaves the record untouched", "");
            Check(appendMgr.AppendSeparator(fakeHwnd, " ", 1200), "tail: AppendSeparator accepts a fresh same-window space", "");
            Check(appendMgr.Last.Separator == "  " && appendMgr.Last.TimestampMs == 1200,
                  "tail: AppendSeparator extends the tail and refreshes its timestamp", "");
            Check(!appendMgr.AppendSeparator(fakeHwnd, " ", 2201), "tail: AppendSeparator rejects an expired record", "");
            Check(appendMgr.Last == null, "tail: expired append clears the record", "");
            LastSegmentManager enabledMgr = new LastSegmentManager();
            enabledMgr.Record(fakeHwnd, "hello", "en", " ", 1000);
            enabledMgr.Enabled = false;
            Check(enabledMgr.Last == null, "tail: disabling tracking discards the old segment and its tail", "");
            enabledMgr.Enabled = true;
            Check(enabledMgr.Peek(fakeHwnd, 1001) == null, "tail: the segment does not come back when tracking is re-enabled", "");

            // (m) a hypothetical stuck-Shift fix must NOT be stored as actual text when it
            // was not applied: monitor mode and the MaxAutoRetypeLength guard.
            AppConfig monRawCfg = tailCfg.Clone();
            monRawCfg.Mode = AppConfig.ModeMonitor;
            RecordingCorrector recMonRaw = new RecordingCorrector();
            KeyboardPipeline pipeMonRaw = new KeyboardPipeline(monRawCfg,
                new Detector(models, DetectorOptions.FromConfig(monRawCfg)), recMonRaw,
                delegate { return segClock; }, new GameDetector(monRawCfg, new FakeWindowProbe()));
            FeedChars(pipeMonRaw, "\u0421\u041b\u043e\u0432\u043e", "ru", fakeHwnd, null);
            PressVk(pipeMonRaw, Native.VK_SPACE, false, "ru", fakeHwnd, null);
            LastSegmentRecord monRawSeg = pipeMonRaw.PeekSegment(fakeHwnd, segClock);
            Check(recMonRaw.Retypes.Count == 0 && monRawSeg != null
                  && monRawSeg.Text == "\u0421\u041b\u043e\u0432\u043e" && monRawSeg.Separator == " ",
                  "tail: monitor records the raw 'СЛово', not the hypothetical case-fixed text",
                  monRawSeg == null ? "(null)" : monRawSeg.Text + "/" + Show(monRawSeg.Separator));
            AppConfig maxRawCfg = tailCfg.Clone();
            maxRawCfg.MaxAutoRetypeLength = 4;
            RecordingCorrector recMaxRaw = new RecordingCorrector();
            KeyboardPipeline pipeMaxRaw = new KeyboardPipeline(maxRawCfg,
                new Detector(models, DetectorOptions.FromConfig(maxRawCfg)), recMaxRaw,
                delegate { return segClock; }, new GameDetector(maxRawCfg, new FakeWindowProbe()));
            FeedChars(pipeMaxRaw, "\u0421\u041b\u043e\u0432\u043e", "ru", fakeHwnd, null);
            PressVk(pipeMaxRaw, Native.VK_SPACE, false, "ru", fakeHwnd, null);
            LastSegmentRecord maxRawSeg = pipeMaxRaw.PeekSegment(fakeHwnd, segClock);
            Check(recMaxRaw.Retypes.Count == 0 && maxRawSeg != null
                  && maxRawSeg.Text == "\u0421\u041b\u043e\u0432\u043e" && maxRawSeg.Separator == " ",
                  "tail: a skipped CaseFix above maxAutoRetypeLength keeps the raw text in the segment",
                  maxRawSeg == null ? "(null)" : maxRawSeg.Text + "/" + Show(maxRawSeg.Separator));

            // (n) a manual toggle pins the word, not just the text before punctuation:
            // punctuation may still terminate the run without re-evaluating the pinned word.
            RecordingCorrector recPinP = new RecordingCorrector();
            KeyboardPipeline pipePinP = new KeyboardPipeline(tailCfg,
                new Detector(models, DetectorOptions.FromConfig(tailCfg)), recPinP,
                delegate { return segClock; }, new GameDetector(tailCfg, new FakeWindowProbe()));
            FeedLetters(pipePinP, "next", "en", fakeHwnd, null);
            DoubleShiftTap(pipePinP, fakeHwnd, null, segClock);
            CheckPlan(recPinP, 0, 4, "\u0442\u0443\u0447\u0435", "ru", "tail: pin punctuation test toggles 'next' to 'туче'");
            Check(pipePinP.PinActive, "tail: the toggled word is pinned before punctuation", "");
            PressVk(pipePinP, Native.VK_OEM_2, false, "ru", fakeHwnd, null); // RU '/' key = '.'
            Check(pipePinP.PinnedSkips == 1 && recPinP.Retypes.Count == 1,
                  "tail: punctuation after a manually toggled word still matches the pin (no re-conversion)",
                  "skips=" + pipePinP.PinnedSkips + " retypes=" + recPinP.Retypes.Count);
            LastSegmentRecord pinPSeg = pipePinP.PeekSegment(fakeHwnd, segClock);
            Check(pinPSeg != null && pinPSeg.Text == "\u0442\u0443\u0447\u0435." && pinPSeg.Separator == "",
                  "tail: pinned word + punctuation is the next full segment",
                  pinPSeg == null ? "(null)" : pinPSeg.Text + "/" + Show(pinPSeg.Separator));

            // (o) maxAutoRetypeLength guards the WHOLE replaced fragment, including the
            // accumulated literal spaces; before, only word+lead were counted.
            AppConfig limCfg = tailCfg.Clone();
            limCfg.MaxAutoRetypeLength = 6;
            RecordingCorrector recLim = new RecordingCorrector();
            KeyboardPipeline pipeLim = new KeyboardPipeline(limCfg,
                new Detector(models, DetectorOptions.FromConfig(limCfg)), recLim,
                delegate { return segClock; }, new GameDetector(limCfg, new FakeWindowProbe()));
            FeedLetters(pipeLim, "hello", "en", fakeHwnd, null);
            PressVk(pipeLim, Native.VK_SPACE, false, "en", fakeHwnd, null);
            PressVk(pipeLim, Native.VK_SPACE, false, "en", fakeHwnd, null);
            DoubleShiftTap(pipeLim, fakeHwnd, null, segClock);
            Check(recLim.Retypes.Count == 0, "tail: word+two spaces (7 chars) over maxAutoRetypeLength=6 is a safe no-op",
                  "retypes=" + recLim.Retypes.Count);

            // (p) leading punctuation keeps its own layout across layout changes.  A wrong
            // LeadLayout used to convert it in the wrong direction / leave it untranslated.
            RecordingCorrector recLeadMix = new RecordingCorrector();
            KeyboardPipeline pipeLeadMix = new KeyboardPipeline(tailCfg,
                new Detector(models, DetectorOptions.FromConfig(tailCfg)), recLeadMix,
                delegate { return segClock; }, new GameDetector(tailCfg, new FakeWindowProbe()));
            pipeLeadMix.HandleKeyDown(Native.VK_OEM_7, false, false, "en", fakeHwnd, false, null, false, segClock); // '\''
            FeedLetters(pipeLeadMix, "gh", "en", fakeHwnd, null);
            PressVk(pipeLeadMix, Native.VK_SPACE, false, "ru", fakeHwnd, null); // layout changed mid-word
            LastSegmentRecord leadMixSeg = pipeLeadMix.PeekSegment(fakeHwnd, segClock);
            Check(leadMixSeg != null && leadMixSeg.LeadLayout == "en" && leadMixSeg.LeadText == "'",
                  "tail: mismatch path stores the lead apostrophe with its original EN layout",
                  leadMixSeg == null ? "(null)" : Show(leadMixSeg.LeadText) + "/" + leadMixSeg.LeadLayout);
            DoubleShiftTap(pipeLeadMix, fakeHwnd, null, segClock);
            CheckPlan(recLeadMix, 0, 4, "\u044d\u043f\u0440 ", "ru", "tail: mismatch path converts apostrophe EN->RU ('э') and word -> 'эпр ' with backspaces=4");

            RecordingCorrector recLeadMain = new RecordingCorrector();
            KeyboardPipeline pipeLeadMain = new KeyboardPipeline(tailCfg,
                new Detector(models, DetectorOptions.FromConfig(tailCfg)), recLeadMain,
                delegate { return segClock; }, new GameDetector(tailCfg, new FakeWindowProbe()));
            PressVk(pipeLeadMain, Native.VK_OEM_2, false, "ru", fakeHwnd, null); // '.' typed in RU
            FeedLetters(pipeLeadMain, "hello", "en", fakeHwnd, null);
            PressVk(pipeLeadMain, Native.VK_SPACE, false, "en", fakeHwnd, null);
            LastSegmentRecord leadMainSeg = pipeLeadMain.PeekSegment(fakeHwnd, segClock);
            Check(leadMainSeg != null && leadMainSeg.LeadLayout == "ru" && leadMainSeg.LeadText == ".",
                  "tail: main evaluation path stores the lead '.' with its original RU layout",
                  leadMainSeg == null ? "(null)" : Show(leadMainSeg.LeadText) + "/" + leadMainSeg.LeadLayout);
            DoubleShiftTap(pipeLeadMain, fakeHwnd, null, segClock);
            CheckPlan(recLeadMain, 0, 7, ".\u0440\u0443\u0434\u0434\u0449 ", "ru", "tail: main path keeps RU '.' literal instead of turning it into 'ю'");

            // (q) after overflow, punctuation with an empty buffer starts a fresh token;
            // it must clear Dropped so the next word can be buffered and converted normally.
            RecordingCorrector recOver2 = new RecordingCorrector();
            KeyboardPipeline pipeOver2 = new KeyboardPipeline(tailCfg,
                new Detector(models, DetectorOptions.FromConfig(tailCfg)), recOver2,
                delegate { return segClock; }, new GameDetector(tailCfg, new FakeWindowProbe()));
            FeedLetters(pipeOver2, new string('a', WordBuffer.MaxLength + 1), "en", fakeHwnd, null);
            pipeOver2.HandleKeyDown(0x37, true, false, "en", fakeHwnd, false, null, false, segClock); // '&' after overflow
            LastSegmentRecord over2Seg = pipeOver2.PeekSegment(fakeHwnd, segClock);
            Check(over2Seg != null && over2Seg.Text == "&" && over2Seg.Separator == "",
                  "tail: punctuation after an empty dropped buffer starts a fresh segment",
                  over2Seg == null ? "(null)" : over2Seg.Text + "/" + Show(over2Seg.Separator));
            FeedLetters(pipeOver2, "ghbdtn", "en", fakeHwnd, null);
            PressVk(pipeOver2, Native.VK_SPACE, false, "en", fakeHwnd, null);
            CheckPlan(recOver2, 0, 7, "?\u043f\u0440\u0438\u0432\u0435\u0442", "ru", "tail: after overflow+'&' the next word is converted with the '&' lead");

            // ---- [21/21] v0.15.3: a punctuation key that is a letter in the other layout ----
            // stays in the current word.  "e;t" is the physical spelling of "\u0443\u0436\u0435"
            // in EN: ';' is the RU letter \u0436, so treating it as a word terminator used to
            // leave only the final 't' in the buffer and double Shift converted just that 't'.
            Console.WriteLine();
            Console.WriteLine("[21/21] v0.15.3: punctuation keys that are letters in the other layout");
            Mark("embedded punctuation");
            long embClock = 13000000;
            AppConfig embCfg = tailCfg.Clone();
            embCfg.EvaluateOnPunctuation = true;
            Check(LayoutMap.IsAmbiguousLetterKey(';', "en") && LayoutMap.IsAmbiguousLetterKey('[', "en")
                  && LayoutMap.IsAmbiguousLetterKey(',', "en") && LayoutMap.IsAmbiguousLetterKey('.', "en")
                  && LayoutMap.IsAmbiguousLetterKey('`', "en") && LayoutMap.IsAmbiguousLetterKey('\'', "en"),
                  "embedded punctuation: EN '; [ , . ` ' are letters in the RU layout", "");
            Check(!LayoutMap.IsAmbiguousLetterKey('?', "en") && !LayoutMap.IsAmbiguousLetterKey(';', "ru")
                  && !LayoutMap.IsAmbiguousLetterKey('a', "en") && !LayoutMap.IsAmbiguousLetterKey('1', "en"),
                  "embedded punctuation: ordinary punctuation/letters/layout are not ambiguous", "");

            // (a) the exact report: e;t (RU \u0443\u0436\u0435 typed in EN) + double Shift.
            RecordingCorrector recEmb = new RecordingCorrector();
            KeyboardPipeline pipeEmb = new KeyboardPipeline(embCfg,
                new Detector(models, DetectorOptions.FromConfig(embCfg)), recEmb,
                delegate { return embClock; }, new GameDetector(embCfg, new FakeWindowProbe()));
            FeedChars(pipeEmb, "e;t", "en", fakeHwnd, null);
            CheckEq(pipeEmb.CurrentBuffer, "e;t", "embedded punctuation: e;t stays one current word");
            DoubleShiftTap(pipeEmb, fakeHwnd, null, embClock);
            CheckPlan(recEmb, 0, 3, "\u0443\u0436\u0435", "ru", "embedded punctuation: double Shift converts all of e;t to \u0443\u0436\u0435");
            CheckEq(pipeEmb.CurrentBuffer, "\u0443\u0436\u0435", "embedded punctuation: the whole converted word stays in the buffer");
            PressVk(pipeEmb, Native.VK_SPACE, false, "en", fakeHwnd, null);
            Check(recEmb.Retypes.Count == 1, "embedded punctuation: Space after the manual toggle sends no extra retype",
                  "retypes=" + recEmb.Retypes.Count);
            LastSegmentRecord embSeg = pipeEmb.PeekSegment(fakeHwnd, embClock);
            Check(embSeg != null && embSeg.Text == "\u0443\u0436\u0435" && embSeg.Layout == "ru" && embSeg.Separator == " ",
                  "embedded punctuation: the whole converted word + space is the next segment",
                  embSeg == null ? "(null)" : embSeg.Text + "/" + embSeg.Layout + " sep=" + Show(embSeg.Separator));
            DoubleShiftTap(pipeEmb, fakeHwnd, null, embClock);
            CheckPlan(recEmb, 1, 4, "e;t ", "en", "embedded punctuation: the next gesture returns e;t with its space");

            // (b) the same word auto-converts as a whole on Space (no manual gesture).
            RecordingCorrector recEmbAuto = new RecordingCorrector();
            KeyboardPipeline pipeEmbAuto = new KeyboardPipeline(embCfg,
                new Detector(models, DetectorOptions.FromConfig(embCfg)), recEmbAuto,
                delegate { return embClock; }, new GameDetector(embCfg, new FakeWindowProbe()));
            FeedChars(pipeEmbAuto, "e;t", "en", fakeHwnd, null);
            PressVk(pipeEmbAuto, Native.VK_SPACE, false, "en", fakeHwnd, null);
            CheckPlan(recEmbAuto, 0, 3, "\u0443\u0436\u0435", "ru", "embedded punctuation: Space auto-converts e;t to \u0443\u0436\u0435 as a whole");
            Check(recEmbAuto.Retypes.Count == 1, "embedded punctuation: auto-conversion sends exactly one retype",
                  "retypes=" + recEmbAuto.Retypes.Count);
            DoubleShiftTap(pipeEmbAuto, fakeHwnd, null, embClock);
            CheckPlan(recEmbAuto, 1, 4, "e;t ", "en", "embedded punctuation: after auto-conversion the gesture restores the full raw word");

            // (c) other common words: different ambiguous punctuation keys (; , ' [ ] `).
            // The last eight entries contain the dot key: in RU it is the letter \u044e.
            string[] embKeys = new string[] { "nj;t", "vj;tn", "lf;t", "xnj,s", "gj;fkeqcnf", "gj'nb", "b[", "to`",
                                                "rk.x", "k.,k.", "levf.", "bcrk.xtybt", "cj.p", "n.hmvf", "g.ht", "rjvgm.nth" };
            string[] embWords = new string[] { "\u0442\u043e\u0436\u0435", "\u043c\u043e\u0436\u0435\u0442", "\u0434\u0430\u0436\u0435", "\u0447\u0442\u043e\u0431\u044b", "\u043f\u043e\u0436\u0430\u043b\u0443\u0439\u0441\u0442\u0430", "\u043f\u043e\u044d\u0442\u0438", "\u0438\u0445", "\u0435\u0449\u0451",
                                                "\u043a\u043b\u044e\u0447", "\u043b\u044e\u0431\u043b\u044e", "\u0434\u0443\u043c\u0430\u044e", "\u0438\u0441\u043a\u043b\u044e\u0447\u0435\u043d\u0438\u0435", "\u0441\u043e\u044e\u0437", "\u0442\u044e\u0440\u044c\u043c\u0430", "\u043f\u044e\u0440\u0435", "\u043a\u043e\u043c\u043f\u044c\u044e\u0442\u0435\u0440" };
            bool[] embAuto = new bool[] { true, true, true, true, true, true, false, false,
                                           true, true, true, true, true, true, true, true };
            for (int ei = 0; ei < embKeys.Length; ei++)
            {
                RecordingCorrector recOne = new RecordingCorrector();
                KeyboardPipeline pipeOne = new KeyboardPipeline(embCfg,
                    new Detector(models, DetectorOptions.FromConfig(embCfg)), recOne,
                    delegate { return embClock; }, new GameDetector(embCfg, new FakeWindowProbe()));
                FeedChars(pipeOne, embKeys[ei], "en", fakeHwnd, null);
                CheckEq(pipeOne.CurrentBuffer, embKeys[ei], "embedded punctuation: " + embKeys[ei] + " stays one current word");
                DoubleShiftTap(pipeOne, fakeHwnd, null, embClock);
                CheckPlan(recOne, 0, embKeys[ei].Length, embWords[ei], "ru",
                          "embedded punctuation: double Shift converts all of " + embKeys[ei] + " to " + embWords[ei]);

                RecordingCorrector recAutoOne = new RecordingCorrector();
                KeyboardPipeline pipeAutoOne = new KeyboardPipeline(embCfg,
                    new Detector(models, DetectorOptions.FromConfig(embCfg)), recAutoOne,
                    delegate { return embClock; }, new GameDetector(embCfg, new FakeWindowProbe()));
                FeedChars(pipeAutoOne, embKeys[ei], "en", fakeHwnd, null);
                PressVk(pipeAutoOne, Native.VK_SPACE, false, "en", fakeHwnd, null);
                if (embAuto[ei])
                {
                    CheckPlan(recAutoOne, 0, embKeys[ei].Length, embWords[ei], "ru",
                              "embedded punctuation: Space auto-converts " + embKeys[ei] + " to " + embWords[ei]);
                    Check(recAutoOne.Retypes.Count == 1, "embedded punctuation: one auto-retype for " + embKeys[ei],
                          "retypes=" + recAutoOne.Retypes.Count);
                }
                else
                {
                    // Single-visible-letter tokens remain protected from AUTO-conversion, but
                    // the whole hand-typed token is still toggleable and keeps its letters.
                    Check(recAutoOne.Retypes.Count == 0, "embedded punctuation: auto rule is unchanged for " + embKeys[ei],
                          "retypes=" + recAutoOne.Retypes.Count);
                }
            }

            // (c2) the same letters can open a word.  A leading ';' ',' '[' is kept as
            // leading punctuation; the detector must consider it part of the word too.
            string[] embLeadKeys = new string[] { ",snm", ",sk", ",jkmit", "[jhjij", ";bnm" };
            string[] embLeadWords = new string[] { "\u0431\u044b\u0442\u044c", "\u0431\u044b\u043b", "\u0431\u043e\u043b\u044c\u0448\u0435", "\u0445\u043e\u0440\u043e\u0448\u043e", "\u0436\u0438\u0442\u044c" };
            for (int li = 0; li < embLeadKeys.Length; li++)
            {
                RecordingCorrector recLeadOne = new RecordingCorrector();
                KeyboardPipeline pipeLeadOne = new KeyboardPipeline(embCfg,
                    new Detector(models, DetectorOptions.FromConfig(embCfg)), recLeadOne,
                    delegate { return embClock; }, new GameDetector(embCfg, new FakeWindowProbe()));
                FeedChars(pipeLeadOne, embLeadKeys[li], "en", fakeHwnd, null);
                CheckEq(pipeLeadOne.CurrentBuffer, embLeadKeys[li].Substring(1),
                        "embedded punctuation: leading key of " + embLeadKeys[li] + " stays attached as a lead");
                DoubleShiftTap(pipeLeadOne, fakeHwnd, null, embClock);
                CheckPlan(recLeadOne, 0, embLeadKeys[li].Length, embLeadWords[li], "ru",
                          "embedded punctuation: double Shift includes the leading key for " + embLeadKeys[li]);

                RecordingCorrector recLeadAuto = new RecordingCorrector();
                KeyboardPipeline pipeLeadAuto = new KeyboardPipeline(embCfg,
                    new Detector(models, DetectorOptions.FromConfig(embCfg)), recLeadAuto,
                    delegate { return embClock; }, new GameDetector(embCfg, new FakeWindowProbe()));
                FeedChars(pipeLeadAuto, embLeadKeys[li], "en", fakeHwnd, null);
                PressVk(pipeLeadAuto, Native.VK_SPACE, false, "en", fakeHwnd, null);
                CheckPlan(recLeadAuto, 0, embLeadKeys[li].Length, embLeadWords[li], "ru",
                          "embedded punctuation: Space auto-converts the leading-letter word " + embLeadKeys[li]);
                Check(recLeadAuto.Retypes.Count == 1, "embedded punctuation: one auto-retype for leading " + embLeadKeys[li],
                      "retypes=" + recLeadAuto.Retypes.Count);
            }

            // (d) normal English punctuation at the end of a known word must not become a
            // phone number of accidental conversions when the word is continued or terminated.
            RecordingCorrector recHelloSemi = new RecordingCorrector();
            KeyboardPipeline pipeHelloSemi = new KeyboardPipeline(embCfg,
                new Detector(models, DetectorOptions.FromConfig(embCfg)), recHelloSemi,
                delegate { return embClock; }, new GameDetector(embCfg, new FakeWindowProbe()));
            FeedChars(pipeHelloSemi, "hello;", "en", fakeHwnd, null);
            PressVk(pipeHelloSemi, Native.VK_SPACE, false, "en", fakeHwnd, null);
            Check(recHelloSemi.Retypes.Count == 0, "embedded punctuation: kept English 'hello;' is never auto-retyped",
                  "retypes=" + recHelloSemi.Retypes.Count);
            LastSegmentRecord helloEmbSeg = pipeHelloSemi.PeekSegment(fakeHwnd, embClock);
            Check(helloEmbSeg != null && helloEmbSeg.Text == "hello;" && helloEmbSeg.Separator == " ",
                  "embedded punctuation: kept 'hello;' + space is recorded as one literal tail",
                  helloEmbSeg == null ? "(null)" : helloEmbSeg.Text + "/sep=" + Show(helloEmbSeg.Separator));
            RecordingCorrector recApos = new RecordingCorrector();
            KeyboardPipeline pipeApos = new KeyboardPipeline(embCfg,
                new Detector(models, DetectorOptions.FromConfig(embCfg)), recApos,
                delegate { return embClock; }, new GameDetector(embCfg, new FakeWindowProbe()));
            FeedChars(pipeApos, "don't", "en", fakeHwnd, null);
            CheckEq(pipeApos.CurrentBuffer, "don't", "embedded punctuation: English contraction stays whole in the buffer");
            PressVk(pipeApos, Native.VK_SPACE, false, "en", fakeHwnd, null);
            Check(recApos.Retypes.Count == 0, "embedded punctuation: English contraction is kept", "retypes=" + recApos.Retypes.Count);

            // ---- [22/22] v0.15.4: CapsLock case for words with punctuation letters ----
            // With CapsLock on, a letter key produces uppercase, but ';' in EN stays ';'.
            // Converting "E;T" used to produce "\u0423\u0436\u0415" (\u0423\u0436\u0415): the middle letter lost its caps.
            Console.WriteLine();
            Console.WriteLine("[22/22] v0.15.4: CapsLock case of words containing punctuation letters");
            Mark("caps lock case");
            long capsClock = 15000000;
            AppConfig capsCfg = tailCfg.Clone();
            capsCfg.EvaluateOnPunctuation = true;
            int[] capsKeys = new int[] { 0x45, 0xBA, 0x54 }; // E, ;, T
            Check(LayoutMap.CharForVk(0xBA, false, true, "ru") == '\u0416'
                  && LayoutMap.CharForVk(0xBA, true, true, "ru") == '\u0436'
                  && LayoutMap.CharForVk(0xBA, false, false, "ru") == '\u0436'
                  && LayoutMap.CharForVk(0xBA, true, false, "ru") == '\u0416',
                  "caps: RU ';' key is \u0416 under CapsLock, \u0436 under Shift+CapsLock",
                  "got " + Show(LayoutMap.CharForVk(0xBA, false, true, "ru"))
                  + "/" + Show(LayoutMap.CharForVk(0xBA, true, true, "ru")));
            Check(LayoutMap.CharForVk(0xBA, false, true, "en") == ';', "caps: EN ';' remains punctuation under CapsLock", "");
            CheckEq(LayoutMap.ConvertWithModifiers("E;T", "en", "ru",
                         new byte[] { LayoutMap.Mod(false, true), LayoutMap.Mod(false, true), LayoutMap.Mod(false, true) }),
                     "\u0423\u0416\u0415", "caps: conversion applies the real per-key Shift/CapsLock state");
            // Every physical key in every layout must convert exactly with its real
            // Shift/CapsLock state (all 47 keys x 2 modifiers x 2 states x 6 directions).
            string[] capLayouts = new string[] { LayoutMap.En, LayoutMap.Ru, LayoutMap.Uk };
            int keyConvBad = 0;
            string keyConvDetail = "";
            for (int fl = 0; fl < capLayouts.Length; fl++)
            {
                for (int tl = 0; tl < capLayouts.Length; tl++)
                {
                    if (fl == tl) continue;
                    for (int pos = 0; pos < 47; pos++)
                    {
                        for (int sh = 0; sh < 2; sh++)
                        {
                            for (int cp = 0; cp < 2; cp++)
                            {
                                char src = LayoutMap.CharForPos(pos, sh == 1, cp == 1, capLayouts[fl]);
                                char expected = LayoutMap.CharForPos(pos, sh == 1, cp == 1, capLayouts[tl]);
                                string got = LayoutMap.ConvertWithModifiers(src.ToString(), capLayouts[fl], capLayouts[tl],
                                                                          new byte[] { LayoutMap.Mod(sh == 1, cp == 1) });
                                if (got != expected.ToString())
                                {
                                    if (keyConvBad == 0)
                                        keyConvDetail = capLayouts[fl] + "->" + capLayouts[tl] + " pos=" + pos
                                                        + " shift=" + sh + " caps=" + cp + " " + Show(src)
                                                        + " want " + Show(expected) + " got " + Show(got);
                                    keyConvBad++;
                                }
                            }
                        }
                    }
                }
            }
            Check(keyConvBad == 0, "caps: all 47 keys convert exactly in both directions with Shift/CapsLock",
                  "mismatches=" + keyConvBad + " first=" + keyConvDetail);

            // (a) the reported case, automatic conversion on Space.
            RecordingCorrector recCapsAuto = new RecordingCorrector();
            KeyboardPipeline pipeCapsAuto = new KeyboardPipeline(capsCfg,
                new Detector(models, DetectorOptions.FromConfig(capsCfg)), recCapsAuto,
                delegate { return capsClock; }, new GameDetector(capsCfg, new FakeWindowProbe()));
            FeedKeys(pipeCapsAuto, capsKeys, false, true, "en", fakeHwnd, null);
            CheckEq(pipeCapsAuto.CurrentBuffer, "E;T", "caps: EN keys E ; T under CapsLock buffer as E;T");
            pipeCapsAuto.HandleKeyDown(Native.VK_SPACE, false, true, "en", fakeHwnd, false, null);
            CheckPlan(recCapsAuto, 0, 3, "\u0423\u0416\u0415", "ru",
                      "caps: Space converts E;T under CapsLock to \u0423\u0416\u0415, not \u0423\u0436\u0415");
            DoubleShiftTap(pipeCapsAuto, fakeHwnd, null, capsClock);
            CheckPlan(recCapsAuto, 1, 4, "E;T ", "en",
                      "caps: the gesture after auto-conversion restores the full raw E;T with its space");

            // (b) manual double Shift before the word is terminated.
            RecordingCorrector recCapsManual = new RecordingCorrector();
            KeyboardPipeline pipeCapsManual = new KeyboardPipeline(capsCfg,
                new Detector(models, DetectorOptions.FromConfig(capsCfg)), recCapsManual,
                delegate { return capsClock; }, new GameDetector(capsCfg, new FakeWindowProbe()));
            FeedKeys(pipeCapsManual, capsKeys, false, true, "en", fakeHwnd, null);
            DoubleShiftTap(pipeCapsManual, fakeHwnd, null, capsClock);
            CheckPlan(recCapsManual, 0, 3, "\u0423\u0416\u0415", "ru",
                      "caps: double Shift converts E;T under CapsLock to \u0423\u0416\u0415");
            CheckEq(pipeCapsManual.CurrentBuffer, "\u0423\u0416\u0415", "caps: the converted buffer keeps the CapsLock case");
            pipeCapsManual.HandleKeyDown(Native.VK_SPACE, false, true, "ru", fakeHwnd, false, null);
            Check(recCapsManual.Retypes.Count == 1, "caps: Space after a manual all-caps conversion does not retype it",
                  "retypes=" + recCapsManual.Retypes.Count);

            // (c) Shift+CapsLock produces lowercase letters even on punctuation-as-letter keys.
            RecordingCorrector recCapsShift = new RecordingCorrector();
            KeyboardPipeline pipeCapsShift = new KeyboardPipeline(capsCfg,
                new Detector(models, DetectorOptions.FromConfig(capsCfg)), recCapsShift,
                delegate { return capsClock; }, new GameDetector(capsCfg, new FakeWindowProbe()));
            FeedKeys(pipeCapsShift, capsKeys, true, true, "en", fakeHwnd, null);
            CheckEq(pipeCapsShift.CurrentBuffer, "e:t", "caps: Shift+CapsLock EN E ; T buffer as e:t");
            pipeCapsShift.HandleKeyDown(Native.VK_SPACE, false, true, "en", fakeHwnd, false, null);
            CheckPlan(recCapsShift, 0, 3, "\u0443\u0436\u0435", "ru",
                      "caps: Shift+CapsLock e:t converts to lowercase \u0443\u0436\u0435");

            // (d) typing in the RU layout itself: CapsLock must uppercase \u0436 \u0445 \u0431 \u044e ... keys too.
            RecordingCorrector recRuCaps = new RecordingCorrector();
            KeyboardPipeline pipeRuCaps = new KeyboardPipeline(capsCfg,
                new Detector(models, DetectorOptions.FromConfig(capsCfg)), recRuCaps,
                delegate { return capsClock; }, new GameDetector(capsCfg, new FakeWindowProbe()));
            FeedKeys(pipeRuCaps, capsKeys, false, true, "ru", fakeHwnd, null);
            CheckEq(pipeRuCaps.CurrentBuffer, "\u0423\u0416\u0415", "caps: RU layout with CapsLock buffers \u0423\u0416\u0415");
            pipeRuCaps.HandleKeyDown(Native.VK_SPACE, false, true, "ru", fakeHwnd, false, null);
            Check(recRuCaps.Retypes.Count == 0, "caps: an all-caps RU word is kept as typed",
                  "retypes=" + recRuCaps.Retypes.Count);
            KeyboardPipeline pipeRuShift = new KeyboardPipeline(capsCfg,
                new Detector(models, DetectorOptions.FromConfig(capsCfg)), new RecordingCorrector(),
                delegate { return capsClock; }, new GameDetector(capsCfg, new FakeWindowProbe()));
            FeedKeys(pipeRuShift, capsKeys, true, true, "ru", fakeHwnd, null);
            CheckEq(pipeRuShift.CurrentBuffer, "\u0443\u0436\u0435", "caps: RU layout with Shift+CapsLock buffers \u0443\u0436\u0435");

            // (e) a kept English token recorded with CapsLock must toggle with the right case after Space.
            int[] helloCapsKeys = new int[] { 0x48, 0x45, 0x4C, 0x4C, 0x4F, 0xBA }; // HELLO;
            RecordingCorrector recCapsSeg = new RecordingCorrector();
            KeyboardPipeline pipeCapsSeg = new KeyboardPipeline(capsCfg,
                new Detector(models, DetectorOptions.FromConfig(capsCfg)), recCapsSeg,
                delegate { return capsClock; }, new GameDetector(capsCfg, new FakeWindowProbe()));
            FeedKeys(pipeCapsSeg, helloCapsKeys, false, true, "en", fakeHwnd, null);
            pipeCapsSeg.HandleKeyDown(Native.VK_SPACE, false, true, "en", fakeHwnd, false, null);
            Check(recCapsSeg.Retypes.Count == 0, "caps: kept HELLO; is not auto-converted", "retypes=" + recCapsSeg.Retypes.Count);
            LastSegmentRecord capsSeg = pipeCapsSeg.PeekSegment(fakeHwnd, capsClock);
            Check(capsSeg != null && capsSeg.Text == "HELLO;" && capsSeg.Mods != null && capsSeg.Mods.Length == 6
                  && capsSeg.Mods[5] == LayoutMap.Mod(false, true),
                  "caps: the kept segment stores key modifiers for all six characters",
                  capsSeg == null ? "(null)" : capsSeg.Text + "/mods=" + (capsSeg.Mods == null ? "null" : capsSeg.Mods.Length.ToString()));
            DoubleShiftTap(pipeCapsSeg, fakeHwnd, null, capsClock);
            CheckPlan(recCapsSeg, 0, 7, "\u0420\u0423\u0414\u0414\u0429\u0416 ", "ru",
                      "caps: toggling kept HELLO; gives all-caps \u0420\u0423\u0414\u0414\u0429\u0416");
            DoubleShiftTap(pipeCapsSeg, fakeHwnd, null, capsClock);
            CheckPlan(recCapsSeg, 1, 7, "HELLO; ", "en",
                      "caps: toggling back restores HELLO; with its space");

            // (f) leading punctuation under CapsLock ('\'' -> \u044d, ';' -> \u0436).
            int[] leadCapsKeys = new int[] { 0xDE, 0x4E, 0x4A }; // ' N J
            RecordingCorrector recCapsLead = new RecordingCorrector();
            KeyboardPipeline pipeCapsLead = new KeyboardPipeline(capsCfg,
                new Detector(models, DetectorOptions.FromConfig(capsCfg)), recCapsLead,
                delegate { return capsClock; }, new GameDetector(capsCfg, new FakeWindowProbe()));
            FeedKeys(pipeCapsLead, leadCapsKeys, false, true, "en", fakeHwnd, null);
            CheckEq(pipeCapsLead.CurrentBuffer, "NJ", "caps: leading quote stays a lead, the buffer is NJ");
            pipeCapsLead.HandleKeyDown(Native.VK_SPACE, false, true, "en", fakeHwnd, false, null);
            CheckPlan(recCapsLead, 0, 3, "\u042d\u0422\u041e", "ru",
                      "caps: Space converts 'NJ under CapsLock to \u042d\u0422\u041e");
            RecordingCorrector recCapsLeadManual = new RecordingCorrector();
            KeyboardPipeline pipeCapsLeadManual = new KeyboardPipeline(capsCfg,
                new Detector(models, DetectorOptions.FromConfig(capsCfg)), recCapsLeadManual,
                delegate { return capsClock; }, new GameDetector(capsCfg, new FakeWindowProbe()));
            FeedKeys(pipeCapsLeadManual, leadCapsKeys, false, true, "en", fakeHwnd, null);
            DoubleShiftTap(pipeCapsLeadManual, fakeHwnd, null, capsClock);
            CheckPlan(recCapsLeadManual, 0, 3, "\u042d\u0422\u041e", "ru",
                      "caps: double Shift converts 'NJ under CapsLock to \u042d\u0422\u041e");

            // restore the live layout discovery for anything that runs after the selftest
            LayoutMap.SetInstalledLayoutsForTest(null);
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
            try { cfg = AppConfig.Load(AppConfig.EffectiveConfigPath); }
            catch (Exception) { cfg = new AppConfig(); }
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

        /// <summary>v0.11: feed arbitrary text (any case, any layout) as simulated key events:
        /// finds the VK + Shift combination that produces each character in the given layout.</summary>
        private static void FeedChars(KeyboardPipeline pipeline, string text, string layout, IntPtr hwnd, string proc)
        {
            int[] vks = new int[]
            {
                0x51, 0x57, 0x45, 0x52, 0x54, 0x59, 0x55, 0x49, 0x4F, 0x50,
                0x41, 0x53, 0x44, 0x46, 0x47, 0x48, 0x4A, 0x4B, 0x4C,
                0x5A, 0x58, 0x43, 0x56, 0x42, 0x4E, 0x4D,
                0xC0, 0xDB, 0xDD, 0xDC, 0xBA, 0xDE, 0xBC, 0xBE, 0xBF, 0xBD, 0xBB,
                0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x30
            };
            for (int i = 0; i < text.Length; i++)
            {
                char want = text[i];
                bool sent = false;
                for (int v = 0; v < vks.Length && !sent; v++)
                {
                    for (int s = 0; s < 2 && !sent; s++)
                    {
                        if (LayoutMap.CharForVk(vks[v], s == 1, false, layout) != want) continue;
                        pipeline.HandleKeyDown(vks[v], s == 1, false, layout, hwnd, false, proc);
                        sent = true;
                    }
                }
                if (!sent)
                {
                    Check(false, "FeedChars: cannot synthesize " + Show(want) + " in layout " + layout, "");
                    return;
                }
            }
        }

        private static void PressVk(KeyboardPipeline pipeline, int vk, bool shift, string layout, IntPtr hwnd, string proc)
        {
            pipeline.HandleKeyDown(vk, shift, false, layout, hwnd, false, proc);
        }

        /// <summary>v0.15.4: feed physical keys with an explicit Shift/CapsLock state.</summary>
        private static void FeedKeys(KeyboardPipeline pipeline, int[] vks, bool shift, bool caps,
                                     string layout, IntPtr hwnd, string proc)
        {
            for (int i = 0; i < vks.Length; i++)
                pipeline.HandleKeyDown(vks[i], shift, caps, layout, hwnd, false, proc);
        }

        /// <summary>v0.15.1: a list that was used for a dictionary lookup and is then dropped.
        /// NoInlining makes the lifetime deterministic for the weak-key cache test.</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static WeakReference SeedWeakIndexKey()
        {
            List<string> words = new List<string>();
            words.Add("ephemeron");
            Check(WordDictionary.ContainsStem(words, "ephemerons"), "index: weak-key test list is indexed", "");
            return new WeakReference(words);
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

        /// <summary>Number of non-overlapping occurrences (used by the UIA log-once checks).</summary>
        private static int countOccurrences(string text, string needle)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(needle)) return 0;
            int count = 0;
            int index = 0;
            while (true)
            {
                index = text.IndexOf(needle, index, StringComparison.Ordinal);
                if (index < 0) return count;
                count++;
                index += needle.Length;
            }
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
