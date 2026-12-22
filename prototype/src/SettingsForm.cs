// SettingsForm.cs -- WinForms settings dialog (WinForms is only used for UI, the core is plain BCL).
using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Windows.Forms;

namespace KeyFlow
{
    public sealed class SettingsForm : Form
    {
        private readonly AppConfig _cfg;
        private CheckBox _chkEnabled;
        private CheckBox _chkAutostart;
        private CheckBox _chkLog;
        private CheckBox _chkHotkeys;
        private CheckBox _chkHotkeysMonitor;
        private CheckBox _chkPunct;
        private CheckBox _chkDict;
        private ComboBox _cmbMode;
        private NumericUpDown _numMinLetters;
        private NumericUpDown _numMaxRetype;
        private NumericUpDown _numOov;
        private NumericUpDown[] _thresholds = new NumericUpDown[6];
        private TextBox _txtHotkeyLast;
        private TextBox _txtHotkeySel;
        private TextBox _txtHotkeyAddWord;
        private TextBox _txtHotkeyCycleCase;
        private CheckBox _chkSubstitutions;
        private TextBox _txtSubstitutions;
        private TextBox _txtSubstMarker;
        private TextBox _txtExcluded;
        private CheckBox _chkDoubleShift;
        private NumericUpDown _numDoubleShiftWindow;
        private NumericUpDown _numSegmentTimeout;
        private CheckBox _chkGameAuto;
        private CheckBox _chkGameFullscreen;
        private CheckBox _chkPauseInGames;
        private NumericUpDown _numPausePoll;
        private TextBox _txtGames;
        private TextBox _txtUserWords;
        private CheckBox _chkUia;
        private ComboBox _cmbUiaGating;
        private NumericUpDown _numUiaTimeout;
        private CheckBox _chkLearning;
        private CheckBox _chkRedact;
        private CheckBox _chkFixStuckShift;
        private Label _lblLearned;
        private Button _btnClearLearned;
        private Label _lblInfo;
        private Button _btnOk;
        private Button _btnCancel;

        public SettingsForm(AppConfig config, ModelSet models)
        {
            _cfg = config.Clone();
            Text = "KeyFlow settings";
            try { Icon = AppIcons.Load(new Size(32, 32)); } catch { }
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            MinimizeBox = false;
            ClientSize = new Size(572, 900);
            AutoScroll = true;
            AutoScrollMinSize = new Size(566, 1450);
            Font = new Font("Segoe UI", 9f);

            int y = 8;
            Label title = new Label();
            title.Text = AppInfo.SettingsTitle;
            title.Font = new Font("Segoe UI", 10.5f, FontStyle.Bold);
            title.SetBounds(12, y, 520, 22);
            Controls.Add(title);
            y += 28;

            // ---- General ----
            GroupBox g1 = NewGroup("General", 12, y, 536, 172);
            Controls.Add(g1); // v0.8 bugfix: the groups were created but never added to the form
            _chkEnabled = NewCheck(g1, "Enabled (installs the WH_KEYBOARD_LL hook)", 12, 22, _cfg.Enabled, 320);
            NewLabel(g1, "Mode:", 12, 48, 50);
            _cmbMode = new ComboBox();
            _cmbMode.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbMode.Items.Add("Monitor (safe: analyze + log, never sends input)");
            _cmbMode.Items.Add("Active (experimental: replaces mistyped words)");
            _cmbMode.SelectedIndex = _cfg.Mode == AppConfig.ModeActive ? 1 : 0;
            _cmbMode.SetBounds(70, 45, 330, 24);
            g1.Controls.Add(_cmbMode);
            _chkAutostart = NewCheck(g1, "Start with Windows (HKCU\\...\\Run)", 12, 72, _cfg.Autostart, 320);
            _chkLog = NewCheck(g1, "Log decisions to file", 12, 94, _cfg.LogDecisions, 260);
            _chkPunct = NewCheck(g1, "Evaluate on punctuation (soft terminator)", 12, 116, _cfg.EvaluateOnPunctuation, 320);
            _chkRedact = NewCheck(g1, "Hide typed text in the log (metadata only, v0.15)", 12, 138, _cfg.RedactText, 400);
            y += 180;

            // ---- Detection ----
            GroupBox g2 = NewGroup("Detection (score = log10 P(typed) - log10 P(converted))", 12, y, 536, 160);
            Controls.Add(g2);
            NewLabel(g2, "Min letters:", 12, 22, 90);
            _numMinLetters = NewNum(g2, 105, 19, 1, 6, _cfg.AutoMinLetters, 60, 0);
            NewLabel(g2, "Max auto retype:", 200, 22, 110);
            _numMaxRetype = NewNum(g2, 315, 19, 1, 120, _cfg.MaxAutoRetypeLength, 60, 0);
            NewLabel(g2, "OOV penalty:", 400, 22, 90);
            _numOov = NewNum(g2, 470, 19, -12, 0, _cfg.OovPenalty, 55, 2);
            _numOov.Increment = 0.25m;
            _chkDict = NewCheck(g2, "Use word-frequency dictionary (otherwise character n-grams only)", 12, 46, _cfg.UseWordDictionary, 470);
            NewLabel(g2, "Margins (by letter count: <=2, 3, 4, 5, 6, 7+):", 12, 72, 400);
            string[] names = new string[] { "<=2", "3", "4", "5", "6", "7+" };
            for (int i = 0; i < 6; i++)
            {
                NewLabel(g2, names[i], 12 + i * 85, 96, 30);
                _thresholds[i] = NewNum(g2, 44 + i * 85, 93, -5, 10, _cfg.Thresholds[i], 48, 2);
                _thresholds[i].Increment = 0.05m;
            }
            NewLabel(g2, "Convert only when the other layout scores better by more than the margin (score units; 0 = any improvement).", 12, 124, 510);
            y += 168;

            // ---- Hotkeys ----
            GroupBox g3 = NewGroup("Hotkeys (only work in active mode unless allowed below)", 12, y, 536, 156);
            Controls.Add(g3);
            _chkHotkeys = NewCheck(g3, "Register global hotkeys", 12, 22, _cfg.HotkeysEnabled, 300);
            _chkHotkeysMonitor = NewCheck(g3, "Allow hotkeys in monitor mode", 12, 44, _cfg.AllowHotkeysInMonitor, 300);
            NewLabel(g3, "Convert last word:", 12, 70, 120);
            _txtHotkeyLast = NewText(g3, 140, 67, 160, _cfg.HotkeyLastWord);
            NewLabel(g3, "Convert selection:", 320, 70, 120);
            _txtHotkeySel = NewText(g3, 445, 67, 80, _cfg.HotkeySelection);
            NewLabel(g3, "Add word to dictionary:", 12, 96, 160);
            _txtHotkeyAddWord = NewText(g3, 180, 93, 120, _cfg.HotkeyAddWord);
            NewLabel(g3, "Cycle case of selection:", 320, 96, 150);
            _txtHotkeyCycleCase = NewText(g3, 470, 93, 55, _cfg.HotkeyCycleCase);
            y += 164;

            // ---- Exceptions ----
            GroupBox g4 = NewGroup("Exceptions: excluded process names, one per line (e.g. notepad.exe)", 12, y, 536, 94);
            Controls.Add(g4);
            _txtExcluded = new TextBox();
            _txtExcluded.Multiline = true;
            _txtExcluded.ScrollBars = ScrollBars.Vertical;
            _txtExcluded.SetBounds(12, 20, 512, 64);
            _txtExcluded.Text = string.Join("\r\n", _cfg.ExcludedProcesses.ToArray());
            g4.Controls.Add(_txtExcluded);
            y += 102;

            // ---- User dictionary + learning (v0.8) ----
            GroupBox g6 = NewGroup("User dictionary, learning and text fixes (v0.8/v0.11)", 12, y, 536, 206);
            Controls.Add(g6);
            NewLabel(g6, "User words: never auto-converted (one per line; names, brands, abbreviations):", 12, 20, 510);
            _txtUserWords = new TextBox();
            _txtUserWords.Multiline = true;
            _txtUserWords.ScrollBars = ScrollBars.Vertical;
            _txtUserWords.SetBounds(12, 42, 512, 82);
            _txtUserWords.Text = string.Join("\r\n", _cfg.UserWords.ToArray());
            g6.Controls.Add(_txtUserWords);
            _chkLearning = NewCheck(g6, "Learn from corrections (undoing an auto-correction remembers the typed word)", 12, 128, _cfg.LearningEnabled, 510);
            _lblLearned = NewLabel(g6, "", 12, 152, 300);
            _btnClearLearned = new Button();
            _btnClearLearned.Text = "Clear learned words";
            _btnClearLearned.SetBounds(330, 148, 194, 24);
            _btnClearLearned.Click += delegate { ClearLearnedWords(); };
            g6.Controls.Add(_btnClearLearned);
            _chkFixStuckShift = NewCheck(g6,
                "Fix stuck Shift: 'SLovo' -> 'Slovo' when 'slovo' is a known word (v0.11)",
                12, 176, _cfg.FixStuckShift, 510);
            UpdateLearnedLabel();
            y += 214;

            // ---- Substitutions (v0.12) ----
            GroupBox g8 = NewGroup("Substitutions: word -> template on a terminator (v0.12)", 12, y, 536, 196);
            Controls.Add(g8);
            _chkSubstitutions = NewCheck(g8, "Enable substitutions", 12, 22, _cfg.SubstitutionsEnabled, 300);
            NewLabel(g8, "Caret marker:", 400, 24, 80);
            _txtSubstMarker = NewText(g8, 485, 21, 30, _cfg.SubstitutionMarker);
            NewLabel(g8, "Rules, one per line:  trigger = replacement   ('!'-prefix disables, \\n = new line, marker placed where the caret should go)", 12, 46, 512);
            _txtSubstitutions = new TextBox();
            _txtSubstitutions.Multiline = true;
            _txtSubstitutions.ScrollBars = ScrollBars.Vertical;
            _txtSubstitutions.SetBounds(12, 68, 512, 116);
            _txtSubstitutions.Text = Substitutions.FormatLines(_cfg.SubstitutionRules);
            g8.Controls.Add(_txtSubstitutions);
            y += 204;

            // ---- Double Left Shift toggle + games (v0.3 / v0.2) ----
            GroupBox g5 = NewGroup("Double Left Shift layout toggle + games (anticheat-aware)", 12, y, 536, 168);
            Controls.Add(g5);
            _chkDoubleShift = NewCheck(g5, "Double Left Shift converts the last segment (toggle)", 12, 22, _cfg.DoubleShiftConvertEnabled, 256);
            NewLabel(g5, "Double-shift window (ms):", 12, 48, 150);
            _numDoubleShiftWindow = NewNum(g5, 168, 45, 100, 2000, _cfg.DoubleShiftWindowMs, 64, 0);
            _numDoubleShiftWindow.Increment = 50m;
            NewLabel(g5, "Segment timeout (s):", 12, 74, 150);
            _numSegmentTimeout = NewNum(g5, 168, 71, 1, 3600, _cfg.SegmentConvertTimeoutMs / 1000, 64, 0);
            _chkPauseInGames = NewCheck(g5, "Unload hook while a game is focused", 12, 96, _cfg.PauseHookInGames, 256);
            NewLabel(g5, "Game poll (ms):", 12, 122, 110);
            _numPausePoll = NewNum(g5, 168, 119, 100, 5000, _cfg.PauseHookInGamesPollMs, 64, 0);
            _numPausePoll.Increment = 100m;

            _chkGameAuto = NewCheck(g5, "Auto-detect games (never auto-convert)", 278, 22, _cfg.GameAutoDetect, 250);
            _chkGameFullscreen = NewCheck(g5, "Fullscreen heuristic (no caption, not a browser)", 278, 46, _cfg.GameFullscreenHeuristic, 250);
            NewLabel(g5, "Manual game process patterns (one per line, trailing * = prefix):", 278, 70, 250);
            _txtGames = new TextBox();
            _txtGames.Multiline = true;
            _txtGames.ScrollBars = ScrollBars.Vertical;
            _txtGames.SetBounds(278, 90, 246, 56);
            _txtGames.Text = string.Join("\r\n", _cfg.GameProcesses.ToArray());
            g5.Controls.Add(_txtGames);
            y += 176;

            // ---- UI Automation context gating (v0.9) ----
            GroupBox g7 = NewGroup("UI Automation context (v0.9): password fields, non-editable controls", 12, y, 536, 132);
            Controls.Add(g7);
            _chkUia = NewCheck(g7, "Use UI Automation to detect password fields (recommended)", 12, 22, _cfg.UiaEnabled, 510);
            NewLabel(g7, "Gating:", 12, 52, 60);
            _cmbUiaGating = new ComboBox();
            _cmbUiaGating.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbUiaGating.Items.Add("Password fields only (default)");
            _cmbUiaGating.Items.Add("Full: also never convert in non-editable controls");
            _cmbUiaGating.Items.Add("Off: never call UI Automation");
            _cmbUiaGating.SelectedIndex = _cfg.UiaGating == AppConfig.UiaGatingOff ? 2
                : (_cfg.UiaGating == AppConfig.UiaGatingFull ? 1 : 0);
            _cmbUiaGating.SetBounds(80, 49, 330, 24);
            g7.Controls.Add(_cmbUiaGating);
            NewLabel(g7, "Timeout (ms):", 12, 80, 90);
            _numUiaTimeout = NewNum(g7, 110, 77, Win32UiaContextProbe.MinTimeoutMs, Win32UiaContextProbe.MaxTimeoutMs, _cfg.UiaTimeoutMs, 64, 0);
            _numUiaTimeout.Increment = 10m;
            NewLabel(g7, "Runs on a separate MTA thread; the hook never waits. If UIA cannot describe the control, KeyFlow behaves exactly as before (0.8.1).", 12, 104, 512);
            y += 140;

            string info = "model: " + (models == null ? "?" : models.Path)
                + "  (" + (models == null ? 0 : models.FileBytes / 1024) + " KB gz)"
                + "\r\nru dictionary: " + (models == null || models.Ru == null ? 0 : models.Ru.WordLog10.Count) + " words"
                + ", en dictionary: " + (models == null || models.En == null ? 0 : models.En.WordLog10.Count) + " words"
                + "\r\nconfig: " + AppConfig.EffectiveConfigPath;
            _lblInfo = new Label();
            _lblInfo.Text = info;
            _lblInfo.SetBounds(12, y, 536, 44);
            _lblInfo.ForeColor = Color.DimGray;
            Controls.Add(_lblInfo);
            y += 48;

            _btnOk = new Button();
            _btnOk.Text = "Save";
            _btnOk.SetBounds(380, y, 80, 28);
            _btnOk.Click += delegate { SaveAndClose(); };
            Controls.Add(_btnOk);

            _btnCancel = new Button();
            _btnCancel.Text = "Cancel";
            _btnCancel.SetBounds(466, y, 80, 28);
            _btnCancel.DialogResult = DialogResult.Cancel;
            Controls.Add(_btnCancel);
            AcceptButton = _btnOk;
            CancelButton = _btnCancel;
        }

        public AppConfig Result { get { return _cfg; } }

        // ------------------------------------------------------------------
        private static GroupBox NewGroup(string text, int x, int y, int w, int h)
        {
            GroupBox g = new GroupBox();
            g.Text = text;
            g.SetBounds(x, y, w, h);
            return g;
        }

        private static Label NewLabel(Control parent, string text, int x, int y, int w)
        {
            Label l = new Label();
            l.Text = text;
            l.SetBounds(x, y, w, 20);
            parent.Controls.Add(l);
            return l;
        }

        private static CheckBox NewCheck(Control parent, string text, int x, int y, bool value, int w)
        {
            CheckBox c = new CheckBox();
            c.Text = text;
            c.Checked = value;
            c.SetBounds(x, y, w, 22);
            parent.Controls.Add(c);
            return c;
        }

        private static NumericUpDown NewNum(Control parent, int x, int y, double min, double max, double value, int w, int decimals)
        {
            NumericUpDown n = new NumericUpDown();
            n.Minimum = (decimal)min;
            n.Maximum = (decimal)max;
            n.DecimalPlaces = decimals;
            if (decimals == 0) n.Increment = 1m;
            else n.Increment = 0.01m;
            n.Value = (decimal)Math.Round(value, decimals);
            n.SetBounds(x, y, w, 22);
            parent.Controls.Add(n);
            return n;
        }

        private static TextBox NewText(Control parent, int x, int y, int w, string value)
        {
            TextBox t = new TextBox();
            t.Text = value;
            t.SetBounds(x, y, w, 22);
            parent.Controls.Add(t);
            return t;
        }

        /// <summary>v0.8: 'Clear learned words' action (also called by the self-test).</summary>
        internal void ClearLearnedWords()
        {
            _cfg.LearnedWords.Clear();
            UpdateLearnedLabel();
        }

        private void UpdateLearnedLabel()
        {
            if (_lblLearned == null) return;
            _lblLearned.Text = "learned words: " + _cfg.LearnedWords.Count
                + " (saved with the config; 'Clear' forgets them)";
        }

        // ------------------------------------------------------------------
        private void SaveAndClose()
        {
            uint mods, vk;
            if (!HotkeyWindow.ParseHotkey(_txtHotkeyLast.Text, out mods, out vk))
            {
                MessageBox.Show(this, "Cannot parse the 'convert last word' hotkey. Example: Ctrl+Shift+F11",
                    "KeyFlow", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!HotkeyWindow.ParseHotkey(_txtHotkeySel.Text, out mods, out vk))
            {
                MessageBox.Show(this, "Cannot parse the 'convert selection' hotkey. Example: Ctrl+Shift+2",
                    "KeyFlow", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!HotkeyWindow.ParseHotkey(_txtHotkeyAddWord.Text, out mods, out vk))
            {
                MessageBox.Show(this, "Cannot parse the 'add word to dictionary' hotkey. Example: Ctrl+Shift+3",
                    "KeyFlow", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!HotkeyWindow.ParseHotkey(_txtHotkeyCycleCase.Text, out mods, out vk))
            {
                MessageBox.Show(this, "Cannot parse the 'cycle case of selection' hotkey. Example: Ctrl+Shift+4",
                    "KeyFlow", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _cfg.Enabled = _chkEnabled.Checked;
            _cfg.Mode = _cmbMode.SelectedIndex == 1 ? AppConfig.ModeActive : AppConfig.ModeMonitor;
            _cfg.Autostart = _chkAutostart.Checked;
            _cfg.LogDecisions = _chkLog.Checked;
            _cfg.RedactText = _chkRedact.Checked;
            _cfg.EvaluateOnPunctuation = _chkPunct.Checked;
            _cfg.AutoMinLetters = (int)_numMinLetters.Value;
            _cfg.MaxAutoRetypeLength = (int)_numMaxRetype.Value;
            _cfg.OovPenalty = (double)_numOov.Value;
            _cfg.UseWordDictionary = _chkDict.Checked;
            for (int i = 0; i < 6; i++) _cfg.Thresholds[i] = (double)_thresholds[i].Value;
            _cfg.HotkeysEnabled = _chkHotkeys.Checked;
            _cfg.AllowHotkeysInMonitor = _chkHotkeysMonitor.Checked;
            _cfg.HotkeyLastWord = _txtHotkeyLast.Text.Trim();
            _cfg.HotkeySelection = _txtHotkeySel.Text.Trim();
            _cfg.HotkeyAddWord = _txtHotkeyAddWord.Text.Trim();
            _cfg.HotkeyCycleCase = _txtHotkeyCycleCase.Text.Trim();
            _cfg.ExcludedProcesses.Clear();
            string[] lines = _txtExcluded.Text.Split(new string[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string p = lines[i].Trim();
                if (p.Length > 0) _cfg.ExcludedProcesses.Add(p);
            }
            _cfg.DoubleShiftConvertEnabled = _chkDoubleShift.Checked;
            _cfg.DoubleShiftWindowMs = (int)_numDoubleShiftWindow.Value;
            _cfg.SegmentConvertTimeoutMs = (int)_numSegmentTimeout.Value * 1000;
            _cfg.GameAutoDetect = _chkGameAuto.Checked;
            _cfg.GameFullscreenHeuristic = _chkGameFullscreen.Checked;
            _cfg.PauseHookInGames = _chkPauseInGames.Checked;
            _cfg.PauseHookInGamesPollMs = (int)_numPausePoll.Value;
            _cfg.GameProcesses.Clear();
            string[] games = _txtGames.Text.Split(new string[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < games.Length; i++)
            {
                string p = games[i].Trim();
                if (p.Length > 0) _cfg.GameProcesses.Add(p);
            }
            _cfg.UserWords.Clear();
            string[] userWords = _txtUserWords.Text.Split(new string[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < userWords.Length; i++)
            {
                string w = userWords[i].Trim();
                if (w.Length > 0) _cfg.UserWords.Add(w);
            }
            _cfg.LearningEnabled = _chkLearning.Checked;
            _cfg.FixStuckShift = _chkFixStuckShift.Checked;
            _cfg.SubstitutionsEnabled = _chkSubstitutions.Checked;
            _cfg.SubstitutionMarker = _txtSubstMarker.Text.Trim();
            _cfg.SubstitutionRules = Substitutions.ParseLines(_txtSubstitutions.Text);
            _cfg.UiaEnabled = _chkUia.Checked;
            _cfg.UiaGating = _cmbUiaGating.SelectedIndex == 1 ? AppConfig.UiaGatingFull
                : (_cmbUiaGating.SelectedIndex == 2 ? AppConfig.UiaGatingOff : AppConfig.UiaGatingPassword);
            _cfg.UiaTimeoutMs = (int)_numUiaTimeout.Value;
            _cfg.Normalize();
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}