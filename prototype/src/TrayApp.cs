// TrayApp.cs -- tray icon, menu, mode switching, hotkey dispatch and graceful shutdown.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace KeyFlow
{
    public sealed class TrayApp : ApplicationContext
    {
        private readonly AppConfig _config;
        private readonly Detector _detector;
        private readonly ModelSet _models;
        private readonly KeyboardPipeline _pipeline;
        private readonly HotkeyWindow _hotkeys;
        // v0.15: hidden control used only as a message-loop marshaler (Control.BeginInvoke)
        private readonly Control _uiMarshal = new Control();
        private NotifyIcon _tray;
        private ContextMenuStrip _menu;
        private Timer _timer;
        private Icon _icon;
        private ToolStripMenuItem _itemEnabled;
        private ToolStripMenuItem _itemMonitor;
        private ToolStripMenuItem _itemActive;
        private ToolStripMenuItem _itemPause;
        private ToolStripMenuItem _itemConvertLastWord;
        private ToolStripMenuItem _itemConvertSelection;
        private ToolStripMenuItem _itemAddWord;
        private ToolStripMenuItem _itemCycleCase;
        private ToolStripMenuItem _itemExceptions;
        private ToolStripMenuItem _itemGames;
        private ToolStripMenuItem _itemStatus;
        private bool _exiting;

        public TrayApp(AppConfig config, Detector detector, ModelSet models)
        {
            _config = config;
            _detector = detector;
            _models = models;

            LayoutMap.RefreshInstalledLayouts();   // v0.15: Other(layout) picks a really installed layout
            _pipeline = new KeyboardPipeline(config, detector);
            // v0.15: config save + balloon after learning must run on the UI loop, NOT inside
            // the keyboard hook (that was synchronous disk I/O in the LL hook callback).
            IntPtr marshalHandle = _uiMarshal.Handle;
            _pipeline.SetUiDispatcher(delegate(Action action)
            {
                try
                {
                    if (_uiMarshal.IsHandleCreated && !_uiMarshal.IsDisposed)
                    {
                        _uiMarshal.BeginInvoke((MethodInvoker)delegate { action(); });
                        return;
                    }
                }
                catch { }
                action();
            });
            _pipeline.WordLearned += delegate(string word) { OnWordLearned(word); };
            _pipeline.WordAddedToDictionary += delegate(string word) { OnWordAddedToDictionary(word); };
            _hotkeys = new HotkeyWindow();
            _hotkeys.HotkeyPressed += OnHotkey;
            _hotkeys.QuitRequested += delegate { ExitApp(); };
            _hotkeys.RegisterHotkeys(config);

            BuildTray();
            if (config.Enabled) _pipeline.Install();

            _timer = new Timer();
            _timer.Interval = 100;
            _timer.Tick += delegate { OnTimer(); };
            _timer.Start();
            Logger.Write("KeyFlow started, mode=" + config.Mode + ", enabled=" + config.Enabled);
        }

        // ------------------------------------------------------------------
        private Icon MakeIcon()
        {
            // v0.13: the real logo embedded into the executable (assets/keyflow.ico)
            return AppIcons.Load(SystemInformation.SmallIconSize);
        }

        private void BuildTray()
        {
            _icon = MakeIcon();
            _menu = new ContextMenuStrip();
            _menu.Opening += delegate { RefreshMenu(); };

            _itemStatus = new ToolStripMenuItem("KeyFlow (starting)");
            _itemStatus.Enabled = false;

            _itemEnabled = new ToolStripMenuItem("Enabled");
            _itemEnabled.Click += delegate { ToggleEnabled(); };

            _itemMonitor = new ToolStripMenuItem("Mode: Monitor (safe, does not send input)");
            _itemMonitor.Click += delegate { SetMode(AppConfig.ModeMonitor); };
            _itemActive = new ToolStripMenuItem("Mode: Active (replaces mistyped words)");
            _itemActive.Click += delegate { SetMode(AppConfig.ModeActive); };
            _itemPause = new ToolStripMenuItem("Pause KeyFlow (suspends hook)");
            _itemPause.Click += delegate { TogglePause(); };

            _itemConvertLastWord = new ToolStripMenuItem("Convert last segment (double Left Shift)");
            _itemConvertLastWord.Click += delegate { DoConvertLastWord(); };
            _itemConvertSelection = new ToolStripMenuItem("Convert selection (clipboard)");
            _itemConvertSelection.Click += delegate { DoConvertSelection(); };
            _itemAddWord = new ToolStripMenuItem("Add word to dictionary");
            _itemAddWord.Click += delegate { DoAddWordToDictionary(); };
            _itemCycleCase = new ToolStripMenuItem("Cycle case of selection");
            _itemCycleCase.Click += delegate { DoCycleSelectionCase(); };

            _itemExceptions = new ToolStripMenuItem("Exceptions (excluded applications)");
            _itemGames = new ToolStripMenuItem("Games (never auto-converted)");

            ToolStripMenuItem itemSettings = new ToolStripMenuItem("Settings...");
            itemSettings.Click += delegate { ShowSettings(); };
            // v0.12: the substitution templates are edited in the Settings dialog.
            ToolStripMenuItem itemSubstitutions = new ToolStripMenuItem("Substitutions... (edit triggers)");
            itemSubstitutions.Click += delegate { ShowSettings(); };
            ToolStripMenuItem itemOpenLog = new ToolStripMenuItem("Open log file");
            itemOpenLog.Click += delegate { OpenPath(Logger.LogPath); };
            ToolStripMenuItem itemOpenConfig = new ToolStripMenuItem("Open config folder");
            itemOpenConfig.Click += delegate { OpenPath(AppConfig.ConfigDir); };
            ToolStripMenuItem itemExit = new ToolStripMenuItem("Exit");
            itemExit.Click += delegate { ExitApp(); };

            _menu.Items.Add(_itemStatus);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_itemEnabled);
            _menu.Items.Add(_itemMonitor);
            _menu.Items.Add(_itemActive);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_itemPause);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_itemConvertLastWord);
            _menu.Items.Add(_itemConvertSelection);
            _menu.Items.Add(_itemAddWord);
            _menu.Items.Add(_itemCycleCase);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_itemExceptions);
            _menu.Items.Add(_itemGames);
            _menu.Items.Add(itemSubstitutions);
            _menu.Items.Add(itemSettings);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(itemOpenLog);
            _menu.Items.Add(itemOpenConfig);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(itemExit);

            _tray = new NotifyIcon();
            _tray.Icon = _icon;
            _tray.Text = "KeyFlow";
            _tray.ContextMenuStrip = _menu;
            _tray.Visible = true;
            _tray.DoubleClick += delegate { ShowSettings(); };
            RefreshMenu();
        }

        private void OnTimer()
        {
            try { _pipeline.CheckFocusAndMouse(); }
            catch (Exception ex) { Logger.Error("timer", ex); }
            // v0.15: layouts come and go (Win+Space adds/removes them): refresh the cached
            // installed-layout list about once a second, cheap Win32 call.
            try { if ((++_layoutTick % 10) == 0) LayoutMap.RefreshInstalledLayouts(); }
            catch { }
        }

        private int _layoutTick;

        private void RefreshMenu()
        {
            _itemEnabled.Checked = _config.Enabled;
            _itemMonitor.Checked = _config.Mode != AppConfig.ModeActive;
            _itemActive.Checked = _config.Mode == AppConfig.ModeActive;

            bool hotkeysLive = _config.Enabled && _config.HotkeysEnabled &&
                               (_config.Mode == AppConfig.ModeActive || _config.AllowHotkeysInMonitor);
            bool canToggle = _config.Enabled && _config.DoubleShiftConvertEnabled && _pipeline.CanConvertLastSegment;
            _itemConvertLastWord.Enabled = canToggle;
            _itemConvertLastWord.Text = "Convert last segment (double Left Shift / Ctrl+Shift+1)";
            _itemConvertSelection.Enabled = hotkeysLive;
            // v0.11: the add-word action reads the selection with Ctrl+C, so it needs the
            // same "input is allowed in this mode" gate as the convert-selection hotkey.
            _itemAddWord.Enabled = hotkeysLive;
            _itemAddWord.Text = "Add word to dictionary (" + _config.HotkeyAddWord + ")";
            // v0.12: cycle case uses Ctrl+C/Ctrl+V, so the same input gate applies.
            _itemCycleCase.Enabled = hotkeysLive;
            _itemCycleCase.Text = "Cycle case of selection (" + _config.HotkeyCycleCase + ")";

            _itemPause.Checked = _pipeline.ManualPaused;
            _itemPause.Text = _pipeline.ManualPaused ? "Resume KeyFlow (loads hook)" : "Pause KeyFlow (suspends hook)";
            string hookState = _pipeline.ManualPaused ? "paused"
                : (_pipeline.GameInFocus ? "hook off (game)" : (_pipeline.Installed ? "hook on" : "hook off"));
            _itemStatus.Text = string.Format("KeyFlow: {0}, {1}, {2}, corrections={3}",
                _config.Mode, _config.Enabled ? "enabled" : "disabled", hookState, _pipeline.Corrections);

            // rebuild exceptions submenu
            _itemExceptions.DropDownItems.Clear();
            ToolStripMenuItem add = new ToolStripMenuItem("Exclude current application");
            add.Click += delegate { ExcludeCurrentApp(true); };
            _itemExceptions.DropDownItems.Add(add);
            ToolStripMenuItem remove = new ToolStripMenuItem("Stop excluding current application");
            remove.Click += delegate { ExcludeCurrentApp(false); };
            _itemExceptions.DropDownItems.Add(remove);
            if (_config.ExcludedProcesses.Count > 0) _itemExceptions.DropDownItems.Add(new ToolStripSeparator());
            for (int i = 0; i < _config.ExcludedProcesses.Count; i++)
            {
                string proc = _config.ExcludedProcesses[i];
                ToolStripMenuItem it = new ToolStripMenuItem(proc + "  (click to remove)");
                it.Click += delegate { RemoveExclusion(proc); };
                _itemExceptions.DropDownItems.Add(it);
            }
            if (_config.ExcludedProcesses.Count == 0)
            {
                ToolStripMenuItem none = new ToolStripMenuItem("(none)");
                none.Enabled = false;
                _itemExceptions.DropDownItems.Add(none);
            }

            // rebuild games submenu (manual game list + auto-detection toggles)
            _itemGames.DropDownItems.Clear();
            ToolStripMenuItem addGame = new ToolStripMenuItem("Add current app as game");
            addGame.Click += delegate { AddCurrentGame(true); };
            _itemGames.DropDownItems.Add(addGame);
            ToolStripMenuItem removeGame = new ToolStripMenuItem("Remove current app from games");
            removeGame.Click += delegate { AddCurrentGame(false); };
            _itemGames.DropDownItems.Add(removeGame);
            ToolStripMenuItem autoInfo = new ToolStripMenuItem("Auto-detect games: "
                + (_config.GameAutoDetect ? "on" : "off")
                + (_config.GameFullscreenHeuristic ? ", fullscreen heuristic on" : ", fullscreen heuristic off"));
            autoInfo.Enabled = false;
            _itemGames.DropDownItems.Add(autoInfo);
            if (_config.GameProcesses.Count > 0) _itemGames.DropDownItems.Add(new ToolStripSeparator());
            for (int i = 0; i < _config.GameProcesses.Count; i++)
            {
                string gp = _config.GameProcesses[i];
                ToolStripMenuItem it = new ToolStripMenuItem(gp + "  (click to remove)");
                it.Click += delegate { RemoveGame(gp); };
                _itemGames.DropDownItems.Add(it);
            }
            if (_config.GameProcesses.Count == 0)
            {
                ToolStripMenuItem none = new ToolStripMenuItem("(no manual games; auto-detect only)");
                none.Enabled = false;
                _itemGames.DropDownItems.Add(none);
            }

            string tooltip = "KeyFlow | " + _config.Mode + " | " + (_config.Enabled ? "enabled" : "disabled")
                + (_pipeline.ManualPaused ? " | PAUSED" : (_pipeline.GameInFocus ? " | game: hook off" : ""));
            if (tooltip.Length > 63) tooltip = tooltip.Substring(0, 63);
            _tray.Text = tooltip;
        }

        // ------------------------------------------------------------------
        private void ToggleEnabled()
        {
            _config.Enabled = !_config.Enabled;
            ApplyEnabledState();
            SaveConfig();
            RefreshMenu();
            Balloon("KeyFlow", _config.Enabled ? "Keyboard hook enabled (" + _config.Mode + " mode)." : "Keyboard hook disabled.");
        }

        private void ApplyEnabledState()
        {
            if (_config.Enabled)
            {
                if (!_pipeline.Install()) Balloon("KeyFlow", "Failed to install the keyboard hook. See the log.");
            }
            else
            {
                _pipeline.Uninstall();
            }
        }

        private void SetMode(string mode)
        {
            if (_config.Mode == mode) return;
            _config.Mode = mode;
            SaveConfig();
            RefreshMenu();
            if (mode == AppConfig.ModeActive)
            {
                Balloon("KeyFlow: ACTIVE mode",
                    "KeyFlow will now replace confidently mis-typed words. Turn it off in the tray menu if it interferes.");
                Logger.Write("mode changed to ACTIVE");
            }
            else
            {
                Balloon("KeyFlow: monitor mode", "KeyFlow only logs decisions; no input is sent.");
                Logger.Write("mode changed to MONITOR");
            }
        }

        private void TogglePause()
        {
            bool pause = !_pipeline.ManualPaused;
            _pipeline.SetManualPause(pause);
            SaveConfig();
            RefreshMenu();
            Balloon("KeyFlow", pause
                ? "Paused: the global keyboard hook is unloaded. The process keeps running."
                : "Resumed: the keyboard hook is installed again.");
            Logger.Write("tray pause toggled: manualPaused=" + pause);
        }

        private void OnHotkey(int id)
        {
            if (id == HotkeyWindow.IdLastWord) DoConvertLastWord();
            else if (id == HotkeyWindow.IdSelection) DoConvertSelection();
            else if (id == HotkeyWindow.IdAddWord) DoAddWordToDictionary();
            else if (id == HotkeyWindow.IdCycleCase) DoCycleSelectionCase();
        }

        private void DoConvertLastWord()
        {
            if (!_config.Enabled)
            {
                Balloon("KeyFlow", "KeyFlow is disabled.");
                return;
            }
            if (!_config.DoubleShiftConvertEnabled)
            {
                Balloon("KeyFlow", "Double-Shift conversion is disabled in Settings.");
                return;
            }
            bool ok = _pipeline.ConvertLastWord();
            if (ok) return;
            if (_config.Mode != AppConfig.ModeActive)
                Balloon("KeyFlow", "Monitor mode: the conversion was only written to the log.");
            else
                Balloon("KeyFlow", "Nothing to convert (empty buffer and no last segment, text without letters, or a game window).");
        }

        private void DoConvertSelection()
        {
            string converted = _pipeline.ConvertSelection();
            if (converted == null) Balloon("KeyFlow", "Convert selection failed or nothing was selected. See the log.");
        }

        /// <summary>v0.12: Ctrl+Shift+4 / tray: cycle the case of the selected text.</summary>
        private void DoCycleSelectionCase()
        {
            if (!_config.Enabled)
            {
                Balloon("KeyFlow", "KeyFlow is disabled.");
                return;
            }
            string changed = _pipeline.CycleSelectionCase(new ClipboardSelectionAccessor());
            if (changed == null)
            {
                string reason = _config.Mode == AppConfig.ModeActive || _config.AllowHotkeysInMonitor
                    ? "Could not cycle the case: nothing is selected, the selection has no letters, or the window is protected. See the log."
                    : "Monitor mode does not send Ctrl+C/Ctrl+V. Enable 'Allow hotkeys in monitor mode' or switch to ACTIVE mode.";
                Balloon("KeyFlow", reason);
                return;
            }
            string preview = changed.Replace("\r", " ").Replace("\n", " ");
            if (preview.Length > 60) preview = preview.Substring(0, 60) + "...";
            Balloon("KeyFlow: selection case", "Now: " + preview);
        }

        /// <summary>v0.11: Ctrl+Shift+3 / tray: add the selection (or the last word) to userWords.</summary>
        private void DoAddWordToDictionary()
        {
            if (!_config.Enabled)
            {
                Balloon("KeyFlow", "KeyFlow is disabled.");
                return;
            }
            string selectionError = null;
            string word = _pipeline.AddWordToDictionary(delegate
            {
                // real clipboard access; --selftest injects its own delegate instead
                return Corrector.CopySelectionText(out selectionError);
            });
            if (word == null)
            {
                string reason = _config.Mode == AppConfig.ModeActive || _config.AllowHotkeysInMonitor
                    ? "Nothing was added: no selection and no last word, or the word is already protected. See the log."
                    : "Monitor mode does not send Ctrl+C. Enable 'Allow hotkeys in monitor mode' or switch to ACTIVE mode.";
                if (selectionError != null) reason += " (" + selectionError + ")";
                Balloon("KeyFlow", reason);
                return;
            }
            Balloon("KeyFlow: dictionary", "'" + word + "' added to userWords (all word forms are protected now).");
        }

        private void AddCurrentGame(bool add)
        {
            string proc = _pipeline.LastExternalProcessName;
            if (proc == null)
            {
                Balloon("KeyFlow", "Could not determine the current application.");
                return;
            }
            if (add) _config.AddGameProcess(proc); else _config.RemoveGameProcess(proc);
            SaveConfig();
            RefreshMenu();
            _pipeline.ApplyRuntimeConfig();
            Balloon("KeyFlow", (add ? "Added to games (no auto-correction): " : "Removed from games: ") + proc);
        }

        private void RemoveGame(string proc)
        {
            _config.RemoveGameProcess(proc);
            SaveConfig();
            RefreshMenu();
            _pipeline.ApplyRuntimeConfig();
        }

        private void ExcludeCurrentApp(bool add)
        {
            string proc = _pipeline.LastExternalProcessName;
            if (proc == null)
            {
                Balloon("KeyFlow", "Could not determine the current application.");
                return;
            }
            if (add) _config.AddExclusion(proc); else _config.RemoveExclusion(proc);
            SaveConfig();
            RefreshMenu();
            Balloon("KeyFlow", (add ? "Excluded: " : "No longer excluded: ") + proc);
        }

        private void RemoveExclusion(string proc)
        {
            _config.RemoveExclusion(proc);
            SaveConfig();
            RefreshMenu();
        }

        private void ShowSettings()
        {
            using (SettingsForm form = new SettingsForm(_config, _models))
            {
                if (form.ShowDialog() == DialogResult.OK)
                {
                    ApplySettings(form.Result);
                }
            }
        }

        private void ApplySettings(AppConfig updated)
        {
            _config.CopyFrom(updated);
            _config.Save(AppConfig.EffectiveConfigPath);
            Logger.Enabled = _config.LogDecisions;
            Logger.RedactText = _config.RedactText;
            AppConfig.SetAutostart(_config.Autostart);
            _hotkeys.RegisterHotkeys(_config);
            // v0.8: CopyFrom replaces the word lists, re-point the detector at the new instances
            _detector.SyncFromConfig(_config);
            _pipeline.ApplyRuntimeConfig();
            ApplyEnabledState();
            RefreshMenu();
            Logger.Write("settings saved (userWords=" + _config.UserWords.Count
                         + ", learnedWords=" + _config.LearnedWords.Count
                         + ", substitutions=" + _config.SubstitutionRules.Count + ")");
        }

        /// <summary>v0.11: a word was added to userWords; persist the config.</summary>
        private void OnWordAddedToDictionary(string word)
        {
            SaveConfig();
            RefreshMenu();
            Logger.Write("user dictionary: added '" + word + "' (total " + _config.UserWords.Count + ")");
        }

        /// <summary>v0.8: a word was learned from an undone auto-correction; persist it.</summary>
        private void OnWordLearned(string word)
        {
            SaveConfig();
            RefreshMenu();
            Logger.Write("user dictionary: learned '" + word + "' (total " + _config.LearnedWords.Count + ")");
            Balloon("KeyFlow: learned word",
                "'" + word + "' will not be auto-converted again. Settings -> User dictionary lets you review/clear learned words.");
        }

        private void SaveConfig()
        {
            try { _config.Save(AppConfig.EffectiveConfigPath); }
            catch (Exception ex)
            {
                Logger.Error("save-config", ex);
                Balloon("KeyFlow", "Could not save config: " + ex.Message);
            }
        }

        private void Balloon(string title, string text)
        {
            try
            {
                _tray.BalloonTipTitle = title;
                _tray.BalloonTipText = text;
                _tray.ShowBalloonTip(2500);
            }
            catch { }
        }

        private static void OpenPath(string path)
        {
            try
            {
                if (path == null) return;
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch { }
        }

        private void ExitApp()
        {
            if (_exiting) return;
            _exiting = true;
            Logger.Write("exit requested");
            Cleanup();
            Logger.Flush();   // v0.15: the log is written asynchronously -- drain it before exiting
            ExitThread();
        }

        private void Cleanup()
        {
            try { if (_timer != null) _timer.Stop(); } catch { }
            try { if (_pipeline != null) _pipeline.Dispose(); } catch (Exception ex) { Logger.Error("pipeline-dispose", ex); }
            try { if (_hotkeys != null) _hotkeys.Dispose(); } catch (Exception ex) { Logger.Error("hotkeys-dispose", ex); }
            try { _uiMarshal.Dispose(); } catch { }
            try
            {
                if (_tray != null)
                {
                    _tray.Visible = false;
                    _tray.Dispose();
                    _tray = null;
                }
            }
            catch { }
            try { if (_icon != null) { _icon.Dispose(); _icon = null; } } catch { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Cleanup();
            base.Dispose(disposing);
        }
    }
}