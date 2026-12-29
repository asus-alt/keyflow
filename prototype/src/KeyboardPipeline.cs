// KeyboardPipeline.cs -- WH_KEYBOARD_LL hook, per-window word buffer, evaluation and
// (in active mode only) correction.  Monitor mode NEVER calls into the corrector.
//
// v0.3: double Left Shift is a LAYOUT TOGGLE for the last typed segment, usable at any
// moment: it converts the current (incomplete) buffer if there is one, otherwise the
// last completed "word + separator" segment. Forced conversion to LayoutMap.Other(),
// no statistics involved. Auto-correction on a terminator updates that segment, so the
// gesture exactly reverts the user's original text.
//
// v0.8: user word dictionary + learning from corrections. The Detector already keeps
// userWords/learnedWords; when the user undoes an AUTO-correction of the last segment
// with the double-Shift gesture within LearnWindowMs, the originally typed word is
// added to learnedWords and is never auto-converted again.
//
// v0.9: UI Automation context gating. The polling timer publishes a cached snapshot of
// the focused control (password field? editable?) and HandleKeyDown()/the toggle only
// READ that snapshot: the keyboard hook itself never calls UIA (which can block for
// hundreds of milliseconds).  ContextInfo.Available=false -- the normal answer for
// applications that expose no usable UIA tree, e.g. LibreOffice Writer -- means exactly
// the pre-0.9 behavior.  See UiaContext.cs.
//
// v0.11: two text-quality features plus a dictionary hotkey.
//   * Stuck Shift: on a terminator a word matching ^<Upper><Upper><lower>+$ ("SLovo") is
//     reprinted as the normal capitalized form ("Slovo") when the lower-case form is a
//     known word of the CURRENT layout.  The case fix always runs BEFORE the layout
//     decision, so a single retype can carry both the fixed case and the converted text.
//   * Pinned-by-user: after a manual double-Shift toggle the resulting text is "pinned"
//     for 10 s; the very next terminator that sees exactly that text skips the automatic
//     conversion ("pinned-by-user").  Without this the detector immediately re-applied its
//     (wrong) verdict on Enter: toggling "next" -> "tuche" and pressing Enter converted it
//     back to "next".
//   * Add word to dictionary (Ctrl+Shift+3 / tray item): the selection source is injected
//     as a delegate, so --selftest never touches the real clipboard.
//
// v0.12: two more user-requested features.
//   * Cycle case of the selection (Ctrl+Shift+4 / tray item): the selected text walks
//     Lower -> Title -> Upper -> Lower.  The selection I/O goes through ISelectionAccessor
//     (ClipboardSelectionAccessor in production, a fake in --selftest), so the tests never
//     touch the real clipboard and the keyboard layout is never switched.
//   * Substitutions (text expansion): on a terminator an enabled rule trigger matching the
//     typed word replaces it with the template (multi-line and "|" cursor marker supported).
//     Substitutions are checked BEFORE the stuck-Shift fix and the statistical layout
//     decision: an explicit user template always wins over automatic heuristics.
//
// The key handling logic is isolated in HandleKeyDown()/HandleKeyUp() so --selftest can
// drive it with synthetic key events: no hook is installed and no input is synthesized.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace KeyFlow
{
    public sealed class KeyboardPipeline : IDisposable
    {
        private readonly AppConfig _config;
        private readonly Detector _detector;
        /// <summary>v0.15: pin/substitutions/domain/stuck-Shift/detector rule chain (CorrectionEngine.cs).</summary>
        private readonly CorrectionEngine _engine;
        private readonly ITextCorrector _corrector;
        private readonly Func<long> _clock;
        private readonly LastSegmentManager _segment = new LastSegmentManager();
        private readonly DoubleShiftDetector _doubleShift;
        /// <summary>v0.15: games + UIA snapshot + process-name cache (ForegroundMonitor.cs).</summary>
        private readonly ForegroundMonitor _foreground;
        private readonly WordBuffer _buffer = new WordBuffer();
        private readonly IKeyboardHook _hookHost;
        private bool _gameInFocus;
        private long _lastHookStateChangeMs;
        private string _lastGameProcess;
        private IntPtr _lastForeground = IntPtr.Zero;
        private string _lastExternalProcess;
        private bool _mouseWasDown;
        private bool _disposed;

        // ---- v0.9: UI Automation context snapshot -- moved to ForegroundMonitor (v0.15) ----
        /// <summary>How often the polling timer refreshes the UIA snapshot (~200 ms).</summary>
        public const long ContextRefreshMs = ForegroundMonitor.ContextRefreshMs;

        // the toggle runs on RELEASE of the second Left Shift: while Shift is physically
        // held, synthetic Backspace could be delivered as Shift+Backspace by some apps.
        private bool _pendingToggle;
        private IntPtr _pendingToggleHwnd;
        private string _pendingToggleProcess;

        // ---- v0.11: pin the text produced by a manual toggle (skip the next auto-conversion) ----
        /// <summary>How long the manual-toggle result is protected from auto-conversion.</summary>
        public const long PinLifetimeMs = 10000;
        private bool _pinnedValid;
        private string _pinnedText;
        private string _pinnedLayout;
        private IntPtr _pinnedHwnd;
        private long _pinnedMs;

        // ---- v0.14: domain suffix context: a word that starts right after a word-ending dot ----
        private long _dotPendingMs;   // time of the last word-ending '.' (0 = none)
        private bool _wordAfterDot;   // the current buffer was started right after that dot
        private bool _dotPrevLatin;   // v0.15: the word before that dot is a Latin host label
        private Action<Action> _uiDispatcher;   // v0.15: async marshaller for post-hook events (TrayApp)
        /// <summary>v0.14: how many times the domain-suffix rule overrode the detector.</summary>
        public long DomainContextHits;

        /// <summary>v0.8: window in which undoing an auto-correction teaches the word.</summary>
        public const long LearnWindowMs = 10000;

        /// <summary>How long a leading symbol (e.g. '>') stays attached to the word typed after it.
        /// Generous on purpose: people type the first key, then think, then continue
        /// (and a deliberate quote typed long before a new word must not be grabbed).</summary>
        public const long LeadWindowMs = 5000;

        public long Decisions;
        public long Corrections;
        public long Suppressed;
        public long Toggles;
        /// <summary>Number of words learned from corrections (v0.8).</summary>
        public long LearnedWords;
        /// <summary>Number of stuck-Shift case fixes applied on a terminator (v0.11).</summary>
        public long CaseFixes;
        /// <summary>Number of auto-conversions skipped because the text was toggled manually (v0.11).</summary>
        public long PinnedSkips;
        /// <summary>Number of substitution templates applied on a terminator (v0.12).</summary>
        public long SubstitutionsApplied;
        /// <summary>Number of successful selection case cycles (v0.12).</summary>
        public long CaseCycles;

        /// <summary>v0.15: queue an action to the UI message loop (Control.BeginInvoke) instead
        /// of doing its work inside the keyboard hook. TrayApp uses it for the WordLearned /
        /// WordAdded events, which save config.json and show a balloon (both were blocking the
        /// hook: SaveConfig() ran inside the LL hook callback). Null = run inline (--selftest).</summary>
        public void SetUiDispatcher(Action<Action> dispatcher)
        {
            _uiDispatcher = dispatcher;
        }

        private void PostEvent(Action action)
        {
            Action<Action> d = _uiDispatcher;
            if (d != null)
            {
                try { d(action); return; }
                catch { /* fall through: never lose the event */ }
            }
            action();
        }

        /// <summary>Raised with the learned word key; the tray app saves the config on it.</summary>
        public event Action<string> WordLearned;

        /// <summary>v0.11: raised with the key added by the add-word hotkey/tray item.</summary>
        public event Action<string> WordAddedToDictionary;

        public KeyboardPipeline(AppConfig config, Detector detector)
            : this(config, detector, new Win32Corrector(), null, null, null)
        {
        }

        public KeyboardPipeline(AppConfig config, Detector detector, ITextCorrector corrector)
            : this(config, detector, corrector, null, null, null)
        {
        }

        public KeyboardPipeline(AppConfig config, Detector detector, ITextCorrector corrector,
                                Func<long> clock, GameDetector game)
            : this(config, detector, corrector, clock, game, null)
        {
        }

        public KeyboardPipeline(AppConfig config, Detector detector, ITextCorrector corrector,
                                Func<long> clock, GameDetector game, IKeyboardHook hook)
            : this(config, detector, corrector, clock, game, hook, null)
        {
        }

        /// <summary>v0.9: full constructor with an injectable UIA context probe. Production
        /// passes null (the real Win32/MTA/cached probe is created); --selftest passes a
        /// fake, so the real UI Automation is never called from the tests.</summary>
        public KeyboardPipeline(AppConfig config, Detector detector, ITextCorrector corrector,
                                Func<long> clock, GameDetector game, IKeyboardHook hook,
                                IContextProbe contextProbe)
        {
            if (config == null) throw new ArgumentNullException("config");
            if (detector == null) throw new ArgumentNullException("detector");
            _config = config;
            _detector = detector;
            _engine = new CorrectionEngine(_config, _detector);
            _corrector = corrector ?? new Win32Corrector();
            _clock = clock != null ? clock : new Func<long>(SystemClock);
            _doubleShift = new DoubleShiftDetector(config.DoubleShiftWindowMs);
            _foreground = new ForegroundMonitor(config, game, contextProbe);
            _hookHost = hook != null ? hook : new Win32KeyboardHook(new Native.LowLevelKeyboardProc(HookProc));
            ApplyRuntimeConfig();
            _detector.SyncFromConfig(_config);
        }

        /// <summary>v0.15: monotonic milliseconds. Environment.TickCount is a 32-bit int that
        /// goes negative every 24.9 days of uptime; all the pin/domain/debounce checks compare
        /// "now - then >= 0" and would break at that boundary.</summary>
        private static long SystemClock()
        {
            return Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency;
        }

        public long Now()
        {
            return _clock();
        }

        public bool Installed { get { return _hookHost.Installed; } }
        public bool HookInstalled { get { return _hookHost.Installed; } }
        public bool ManualPaused { get { return _config.ManualPaused; } }
        public bool GameInFocus { get { return _gameInFocus; } }
        public AppConfig Config { get { return _config; } }
        public LastSegmentManager Segment { get { return _segment; } }
        public DoubleShiftDetector DoubleShift { get { return _doubleShift; } }
        public GameDetector Games { get { return _foreground.Games; } }
        /// <summary>v0.9: number of (window, reason) context-block transitions logged.</summary>
        public long ContextBlocks { get { return _foreground.ContextBlocks; } }
        public string CurrentBuffer { get { return _buffer.Text; } }
        public string CurrentBufferLayout { get { return _buffer.StartLayout; } }
        public string LastExternalProcessName { get { return _lastExternalProcess; } }
        /// <summary>v0.9: the UIA context probe (a fake in --selftest).</summary>
        public IContextProbe ContextProbe { get { return _foreground.Probe; } }
        /// <summary>v0.9: last published UIA snapshot (test/diagnostics; may be null).</summary>
        internal ContextInfo ContextSnapshot { get { return _foreground.Snapshot; } }

        /// <summary>True when the double Shift / Ctrl+Shift+F11 action has something to convert right now.</summary>
        public bool CanConvertLastSegment
        {
            get
            {
                if (!_config.Enabled || !_config.DoubleShiftConvertEnabled) return false;
                if (!_buffer.IsEmpty)
                    return LayoutMap.LetterCount(_buffer.Text, _buffer.StartLayout ?? LayoutMap.Unknown) > 0;
                LastSegmentRecord seg = _segment.Peek(Native.GetForegroundWindow(), Now());
                return seg != null && LayoutMap.LetterCount(seg.Text, seg.Layout) > 0;
            }
        }

        /// <summary>v0.15.3: decide whether an ambiguous punctuation key belongs to the
        /// word currently in the buffer.  Non-dot keys are always kept while the buffer is
        /// non-empty (unless an explicit substitution rule has just matched: its template
        /// must still fire on the punctuation key).  A dot needs more care: after an ordinary
        /// Latin label it is the domain separator used by v0.14/v0.15 ("reg.ru").  We keep
        /// it only when the prefix clearly looks like a Russian word typed in EN: a one/two
        /// letter start (k., cj.), a confident detector conversion of the prefix (levf ->
        /// \u0434\u0443\u043c\u0430), or a score that already leans towards the other layout
        /// (bcrk -> \u0438\u0441\u043a\u043b).  The thresholds deliberately leave the neutral
        /// domain label "reg" and all strongly English labels on the old domain path.</summary>
        private bool ShouldBufferPunctuationAsLetter(char ch, string layout)
        {
            if (!_config.EvaluateOnPunctuation) return false;
            if (!LayoutMap.IsAmbiguousLetterKey(ch, layout)) return false;
            // A matched substitution is an explicit template: fire it before the punctuation
            // arrives, exactly as before (CorrectionEngine matches the raw buffer).
            if (_config.SubstitutionsEnabled
                && Substitutions.FindMatch(_config.SubstitutionRules, _buffer.Text) != null)
                return false;
            if (ch != '.') return true;
            string text = _buffer.Text;
            for (int i = 0; i < text.Length; i++)
                if (LayoutMap.IsAmbiguousLetterKey(text[i], layout)) return true;
            if (text.Length <= 2) return true;
            Decision d = _detector.Decide(text, layout);
            return d.Convert || d.Diff < -0.5;
        }

        /// <summary>v0.11: true while the result of a manual toggle is still protected from
        /// the next automatic conversion (one-shot, 10 s, same window).</summary>
        internal bool PinActive { get { return _pinnedValid; } }
        /// <summary>v0.11: text protected by the manual-toggle pin (tests/diagnostics).</summary>
        internal string PinnedText { get { return _pinnedText; } }
        /// <summary>v0.11: layout of the protected text (tests/diagnostics).</summary>
        internal string PinnedLayout { get { return _pinnedLayout; } }

        /// <summary>v0.11: remember the result of a successful manual toggle. The next
        /// terminator that evaluates exactly this text in the same window within
        /// <see cref="PinLifetimeMs"/> must not auto-convert it ("pinned-by-user").</summary>
        private void PinToggledText(string text, string layout, IntPtr hwnd)
        {
            if (string.IsNullOrEmpty(text) || hwnd == IntPtr.Zero)
            {
                ClearPin();
                return;
            }
            _pinnedText = text;
            _pinnedLayout = layout;
            _pinnedHwnd = hwnd;
            _pinnedMs = Now();
            _pinnedValid = true;
        }

        /// <summary>v0.11: forget the manual-toggle protection (focus/click/nav/other key).</summary>
        private void ClearPin()
        {
            _pinnedValid = false;
            _pinnedText = null;
            _pinnedLayout = null;
            _pinnedHwnd = IntPtr.Zero;
            _pinnedMs = 0;
        }

        public void ApplyRuntimeConfig()
        {
            _segment.Enabled = _config.DoubleShiftConvertEnabled;
            _segment.TimeoutMs = _config.SegmentConvertTimeoutMs;
            _doubleShift.WindowMs = _config.DoubleShiftWindowMs;

            // if game-suspension was switched off while the hook is unloaded, bring it back
            if (!_config.PauseHookInGames && _gameInFocus)
            {
                _gameInFocus = false;
                _lastHookStateChangeMs = Now();
                if (_config.Enabled && !_config.ManualPaused) _hookHost.Install();
                Logger.Write("hook resumed: pauseHookInGames is disabled in settings");
            }
        }

        public bool Install()
        {
            if (!_config.Enabled)
            {
                _hookHost.Uninstall();
                return true;
            }
            if (_config.ManualPaused)
            {
                _hookHost.Uninstall();
                Logger.Write("hook not installed: manual pause is on (tray 'Resume KeyFlow')");
                return true;
            }
            IntPtr fg = Native.GetForegroundWindow();
            string proc, reason;
            if (IsGameForeground(fg, null, out proc, out reason))
            {
                _gameInFocus = true;
                _lastGameProcess = proc;
                _lastHookStateChangeMs = Now();
                _hookHost.Uninstall();
                _buffer.Reset();
                _segment.Invalidate();
                _doubleShift.Reset();
                _pendingToggle = false;
                ClearPin();
                Logger.Write("hook suspended: game app=" + (proc == null ? "?" : proc) + " reason=" + reason
                             + " (no global hook is installed while a game is in focus)");
                return true;
            }
            _gameInFocus = false;
            bool ok = _hookHost.Install();
            if (!ok)
            {
                Logger.Write("ERROR SetWindowsHookEx(WH_KEYBOARD_LL) failed, GetLastError=" + Native.LastError());
                return false;
            }
            Logger.Write("hook installed (WH_KEYBOARD_LL), mode=" + _config.Mode
                         + ", doubleShiftConvert=" + _config.DoubleShiftConvertEnabled
                         + ", gameAutoDetect=" + _config.GameAutoDetect
                         + ", pauseHookInGames=" + _config.PauseHookInGames);
            return true;
        }

        public void Uninstall()
        {
            bool wasInstalled = _hookHost.Installed;
            _hookHost.Uninstall();
            _gameInFocus = false;
            _lastHookStateChangeMs = 0;
            _buffer.Reset();
            _segment.Invalidate();
            _doubleShift.Reset();
            _pendingToggle = false;
            ClearPin();
            if (wasInstalled) Logger.Write("hook uninstalled");
        }

        /// <summary>Tray pause: fully unload the hook while the process stays alive.</summary>
        public void SetManualPause(bool paused)
        {
            if (_config.ManualPaused == paused) return;
            _config.ManualPaused = paused;
            _buffer.Reset();
            _segment.Invalidate();
            _doubleShift.Reset();
            _pendingToggle = false;
            ClearPin();
            if (paused)
            {
                bool was = _hookHost.Installed;
                _hookHost.Uninstall();
                _gameInFocus = false;
                _lastHookStateChangeMs = Now();
                Logger.Write("hook suspended manually (tray pause)" + (was ? "" : " [was already unloaded]"));
            }
            else
            {
                Logger.Write("hook resume requested manually (tray)");
                Install();
            }
        }

        internal bool EvaluateForegroundForTest(IntPtr hwnd, string processName)
        {
            return EvaluateForeground(hwnd, processName);
        }

        /// <summary>Polling-timer entry point: fully unload the hook while a game is in
        /// focus and put it back when the game loses focus. Rate-limited by
        /// pauseHookInGamesPollMs to avoid install/uninstall flicker.</summary>
        private bool EvaluateForeground(IntPtr hwnd, string processOverride)
        {
            if (!_config.Enabled) return false;
            if (_config.ManualPaused) return false;

            if (!_config.PauseHookInGames)
            {
                if (!_gameInFocus) return false;
                _gameInFocus = false;
                _lastHookStateChangeMs = Now();
                if (!_hookHost.Installed) _hookHost.Install();
                Logger.Write("hook resumed: pauseHookInGames is disabled");
                return true;
            }

            string proc, reason;
            bool game = IsGameForeground(hwnd, processOverride, out proc, out reason);
            if (game == _gameInFocus) return false;

            long now = Now();
            long poll = _config.PauseHookInGamesPollMs;
            if (poll < 100) poll = 100;
            if (_lastHookStateChangeMs != 0 && now - _lastHookStateChangeMs < poll) return false;

            _gameInFocus = game;
            _lastHookStateChangeMs = now;
            if (game)
            {
                _lastGameProcess = proc;
                bool wasInstalled = _hookHost.Installed;
                if (wasInstalled) _hookHost.Uninstall();
                _buffer.Reset();
                _segment.Invalidate();
                _doubleShift.Reset();
                _pendingToggle = false;
                ClearPin();
                Logger.Write("hook suspended: game app=" + (proc == null ? "?" : proc) + " reason=" + reason
                             + (wasInstalled ? "" : " [hook was already unloaded]"));
            }
            else
            {
                if (!_hookHost.Installed) _hookHost.Install();
                Logger.Write("hook resumed: game no longer in focus (was "
                             + (_lastGameProcess == null ? "?" : _lastGameProcess) + ")");
                _lastGameProcess = null;
            }
            return true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Uninstall();
            // v0.15: ForegroundMonitor owns the UIA probe; disposing it stops the KeyFlow-UIA
            // MTA worker thread (CachedContextProbe forwards IDisposable to the real probe).
            _foreground.Dispose();
        }

        // ------------------------------------------------------------------
        private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode < 0) return Native.CallNextHookEx(_hookHost.Handle, nCode, wParam, lParam);
            try
            {
                Native.KBDLLHOOKSTRUCT ks = (Native.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.KBDLLHOOKSTRUCT));
                if ((ks.flags & (Native.LLKHF_INJECTED | Native.LLKHF_LOWER_IL_INJECTED)) != 0)
                    return Native.CallNextHookEx(_hookHost.Handle, nCode, wParam, lParam);

                int msg = wParam.ToInt32();
                int vk = (int)ks.vkCode;
                long now = Now();

                if (msg == Native.WM_KEYUP || msg == Native.WM_SYSKEYUP)
                {
                    HandleKeyUp(vk, now);
                    return Native.CallNextHookEx(_hookHost.Handle, nCode, wParam, lParam);
                }
                if (msg != Native.WM_KEYDOWN && msg != Native.WM_SYSKEYDOWN)
                    return Native.CallNextHookEx(_hookHost.Handle, nCode, wParam, lParam);

                IntPtr fg = Native.GetForegroundWindow();
                string layout = LayoutMap.LayoutForWindow(fg);
                bool ctrl = IsAnyDown(Native.VK_CONTROL, Native.VK_LCONTROL, Native.VK_RCONTROL);
                bool alt = IsAnyDown(Native.VK_MENU, Native.VK_LMENU, Native.VK_RMENU);
                bool win = IsAnyDown(Native.VK_LWIN, Native.VK_RWIN);
                bool rshift = IsAnyDown(Native.VK_RSHIFT);
                bool shortcut = ctrl || alt || win;
                bool otherModifierHeld = shortcut || rshift;
                bool shift = IsAnyDown(Native.VK_SHIFT, Native.VK_LSHIFT, Native.VK_RSHIFT);
                bool caps = Native.IsToggled(Native.VK_CAPITAL);

                bool suppress = HandleKeyDown(vk, shift, caps, layout, fg, shortcut, null, otherModifierHeld, now);
                if (suppress) return (IntPtr)1;
                return Native.CallNextHookEx(_hookHost.Handle, nCode, wParam, lParam);
            }
            catch (Exception ex)
            {
                Logger.Error("hook", ex);
                return Native.CallNextHookEx(_hookHost.Handle, nCode, wParam, lParam);
            }
        }

        /// <summary>Test/script friendly overload (uses the pipeline clock, shortcuts count as "other modifier held").</summary>
        internal bool HandleKeyDown(int vk, bool shift, bool caps, string layout, IntPtr hwnd, bool shortcutHeld, string processOverride)
        {
            return HandleKeyDown(vk, shift, caps, layout, hwnd, shortcutHeld, processOverride, shortcutHeld, Now());
        }

        /// <summary>Key-down handling. Returns true when the original key must be suppressed.</summary>
        internal bool HandleKeyDown(int vk, bool shift, bool caps, string layout, IntPtr hwnd,
                                    bool shortcutHeld, string processOverride,
                                    bool otherModifierHeld, long nowMs)
        {
            // (0) v0.9: UIA context gating. A password field (and, with uiaGating=full, any
            // non-editable control) must not be buffered, converted or learned: clear the
            // state and let the key reach the application unchanged. Reads a snapshot only.
            if (IsContextBlocked(hwnd, "key"))
            {
                _buffer.Reset();
                _segment.Invalidate();
                _doubleShift.Reset();
                _pendingToggle = false;
                ClearPin();
                ClearDotContext();
                return false;
            }

            // (1) double Left Shift => layout toggle of the last segment (runs on key-up)
            if (_config.DoubleShiftConvertEnabled && _doubleShift.OnKeyDown(vk, nowMs, otherModifierHeld))
            {
                _pendingToggle = true;
                _pendingToggleHwnd = hwnd;
                _pendingToggleProcess = processOverride;
                return false;
            }
            if (IsModifierKey(vk)) return false;

            // (2) invalidate the remembered segment only when the caret/context moves
            if (shortcutHeld)
            {
                _buffer.Reset();
                _segment.Invalidate();
                ClearPin();
                ClearDotContext();
                return false;
            }
            if (vk == Native.VK_ESCAPE || IsNavigationKey(vk))
            {
                _buffer.Reset();
                _segment.Invalidate();
                ClearPin();
                ClearDotContext();
                return false;
            }
            if (vk == Native.VK_BACK)
            {
                _buffer.Backspace();
                _segment.Invalidate();
                ClearPin();
                ClearDotContext();
                return false;
            }

            if (!_config.Enabled)
            {
                _buffer.Reset();
                _segment.Invalidate();
                ClearPin();
                ClearDotContext();
                return false;
            }
            if (hwnd == IntPtr.Zero || layout == LayoutMap.Unknown)
            {
                if (!_buffer.IsEmpty || _pinnedValid)
                    Logger.Write("state reset: no foreground window or unknown layout (hwnd="
                                 + hwnd.ToInt64().ToString("X") + " layout=" + layout + " vk=" + vk
                                 + " buffer=" + Quote(_buffer.Text) + " pin=" + _pinnedValid + ")");
                _buffer.Reset();
                _segment.Invalidate();
                ClearPin();
                ClearDotContext();
                return false;
            }
            if (IsGameForeground(hwnd, processOverride))
            {
                _buffer.Reset();
                _segment.Invalidate();
                ClearPin();
                ClearDotContext();
                return false;
            }
            if (IsSelfOrExcluded(hwnd, processOverride))
            {
                _buffer.Reset();
                _segment.Invalidate();
                ClearPin();
                ClearDotContext();
                return false;
            }

            if (vk == Native.VK_SPACE || vk == Native.VK_RETURN || vk == Native.VK_TAB)
            {
                bool space = vk == Native.VK_SPACE;
                if (!_buffer.IsEmpty)
                {
                    // Enter/Tab may submit a message or move focus.  Evaluate the word,
                    // but invalidate the recorded segment below: it must not be toggled
                    // against a different document/control afterwards.  Space is literal.
                    string separator = space ? " " : "";
                    EvaluateAndMaybeCorrect(layout, '\0', false, hwnd, processOverride, separator, 0);
                    _dotPendingMs = 0;
                }
                else if (space)
                {
                    // The word was already evaluated by the first Space.  Any following
                    // Spaces are part of the same literal tail and must be counted by the
                    // toggle too.  Limit/expiry failure invalidates the record in the manager.
                    _segment.AppendSeparator(hwnd, " ", nowMs);
                }
                else
                {
                    // Enter/Tab with an empty buffer may have sent, submitted or moved focus:
                    // the previously remembered word is no longer anchored at the caret.
                    _segment.Invalidate();
                }
                ClearPin(); // a terminator always drops the manual-toggle pin (one-shot)
                if (!space) _segment.Invalidate();
                _dotPendingMs = 0; // a space/Enter ends the "after the dot" domain context too
                _buffer.Reset();
                return false;
            }

            char ch = LayoutMap.CharForVk(vk, shift, caps, layout);
            if (ch == '\0')
            {
                _buffer.Reset(); // unmodelled key (F-key, numpad, IME, ...)
                // Some of these keys (numpad digits, IME, ...) insert text that we did not
                // observe as characters.  Keeping an old snapshot would retype the wrong range.
                _segment.Invalidate();
                ClearPin();
                ClearDotContext();
                return false;
            }
            if (char.IsLetter(ch) || char.IsDigit(ch))
            {
                if (_buffer.IsEmpty)
                {
                    // a brand-new word: the previous manual toggle is no longer "the word"
                    ClearPin();
                    _wordAfterDot = _dotPendingMs != 0 && nowMs - _dotPendingMs >= 0
                                    && nowMs - _dotPendingMs <= DomainContextMs;
                    _dotPendingMs = 0;
                    _buffer.StartedMs = nowMs;
                }
                _buffer.Append(ch, layout, shift, caps);
                // The overflow happened on this very key: do not leave the previous
                // completed word toggleable while a long, untracked word is on screen.
                if (_buffer.Dropped) _segment.Invalidate();
                return false;
            }

            // punctuation
            if (!_buffer.IsEmpty)
            {
                // An overflowed buffer now holds only a suffix of a much longer word.
                // Its length cannot be used for a reretype; forget both the partial
                // buffer state and the previous segment.
                if (_buffer.Dropped)
                {
                    ClearPin();
                    ClearDotContext();
                    _buffer.Reset();
                    _segment.Invalidate();
                    return false;
                }
                // v0.15.3: in the EN layout ';', '[', ']', ',', '.', '`', '\'' and
                // their shifted forms produce RU letters (\u0436 \u0445 \u044a \u0431 \u044e \u0451 \u044d).
                // When such a key lands inside a word typed without switching layout, it is
                // a letter, not a terminator.  Keep it in the buffer so the complete word is
                // decided on Space/Enter (auto) or on double Shift (manual).  Before this,
                // the early terminator evaluated and reset the partial buffer, so "e;t"
                // became the segment "e;" + a new buffer "t"; double Shift then converted
                // only the 't'.  The detector decides the complete token at its real
                // terminator and keeps genuine English punctuation as typed.
                if (ShouldBufferPunctuationAsLetter(ch, layout))
                {
                    _buffer.Append(ch, layout, shift, caps);
                    if (_buffer.Dropped)
                    {
                        ClearPin();
                        ClearDotContext();
                        _buffer.Reset();
                        _segment.Invalidate();
                    }
                    return false;
                }
                string beforeDotText = _buffer.Text;
                string beforeDotLayout = _buffer.StartLayout;
                // optional soft terminator, evaluated together with the word so that e.g.
                // an EN-layout '&' typed for a RU '?' is converted too
                if (_config.EvaluateOnPunctuation)
                {
                    bool suppressed = EvaluateAndMaybeCorrect(layout, ch, true, hwnd, processOverride, "", LayoutMap.Mod(shift, caps));
                    LastSegmentRecord afterEval = _segment.Last;
                    if (afterEval != null && afterEval.Text != null)
                    {
                        beforeDotText = afterEval.Text;
                        beforeDotLayout = afterEval.Layout;
                    }
                    _buffer.Reset();
                    if (ch == '.') _dotPendingMs = nowMs; else _dotPendingMs = 0;
                    _wordAfterDot = false;
                    _dotPrevLatin = ch == '.' && beforeDotLayout == LayoutMap.En
                                    && DomainSuffix.IsLatinHostLabel(beforeDotText);
                    return suppressed;
                }
                // Evaluation on punctuation is disabled, but the punctuation still reaches
                // the document.  Remember it with the raw word so the manual gesture can
                // replace the whole run.  If the layout changed mid-word, keep the symbol in
                // Separator: it was typed in another layout and must be preserved verbatim.
                string rawLeadLayout;
                byte[] rawLeadMods;
                string rawLead = PunctuationLead(hwnd, Now(), out rawLeadLayout, out rawLeadMods);
                string rawLayout = _buffer.StartLayout ?? layout;
                string rawText = _buffer.Text;
                string rawSeparator = "";
                if (string.Equals(rawLayout, layout, StringComparison.Ordinal)) rawText += ch;
                else rawSeparator = ch.ToString();
                byte[] rawTextMods = _buffer.Mods;
                if (string.Equals(rawLayout, layout, StringComparison.Ordinal))
                    rawTextMods = LayoutMap.AppendMod(rawTextMods, LayoutMap.Mod(shift, caps));
                _segment.Record(hwnd, rawText, rawLayout, rawSeparator, Now(), rawLead, rawLeadLayout,
                                rawTextMods, rawLeadMods);
                ClearPin();
                _buffer.Reset();
                _dotPendingMs = (ch == '.') ? nowMs : 0;
                _wordAfterDot = false;
                _dotPrevLatin = ch == '.' && beforeDotLayout == LayoutMap.En
                                && DomainSuffix.IsLatinHostLabel(beforeDotText);
                return false;
            }
            // Empty buffer: the punctuation starts a run. Remember it (and any punctuation
            // typed right after it) as the last segment so the double-Shift gesture can
            // toggle it later ("&" in EN <-> "?" in RU) and convert it together with the
            // word that follows (a quote typed before the word is part of the same run).
            // Also clear a still-set Dropped flag from a prior overflow: punctuation with
            // an empty buffer is a fresh token start, not a continuation of that long word.
            _buffer.Reset();
            long leadNow = Now();
            string leadText = ch.ToString();
            string leadLayout = layout;
            string leadWhy;
            LastSegmentRecord prevLead = _segment.PeekEx(hwnd, leadNow, out leadWhy);
            if (prevLead != null && string.IsNullOrEmpty(prevLead.Separator)
                && !HasLetters(prevLead.Text) && !HasLetters(ch.ToString())
                && (prevLead.Text ?? "").Length > 0 && (prevLead.Text ?? "").Length < 6
                && leadNow - prevLead.TimestampMs <= 1500)
            {
                leadText = prevLead.Text + ch;
                leadLayout = prevLead.Layout;
            }
            byte[] leadMods = prevLead != null && leadText.Length > 1 ? prevLead.Mods : null;
            leadMods = LayoutMap.AppendMod(leadMods, LayoutMap.Mod(shift, caps));
            _segment.Record(hwnd, leadText, leadLayout, "", leadNow, null, null, leadMods, null);
            _dotPendingMs = 0;
            _wordAfterDot = false;
            _dotPrevLatin = false;
            return false;
        }

        /// <summary>Feed a key-up event; releasing the second Left Shift runs the toggle.</summary>
        internal void HandleKeyUp(int vk, long nowMs)
        {
            _doubleShift.OnKeyUp(vk);
            if (vk == Native.VK_LSHIFT && _pendingToggle)
            {
                _pendingToggle = false;
                ToggleLastSegment(_pendingToggleHwnd, _pendingToggleProcess);
            }
        }

        /// <summary>v0.14: how long after a word-ending dot the next token still counts as a
        /// domain suffix ("reg." + "ru" typed within this window).</summary>
        public const long DomainContextMs = 3000;

        /// <summary>v0.14: the dot context is only valid for the word typed immediately after
        /// the dot; every separator, navigation key, click or focus change clears it.</summary>
        private void ClearDotContext()
        {
            _dotPendingMs = 0;
            _wordAfterDot = false;
            _dotPrevLatin = false;
        }

        /// <summary>Evaluate the buffered word on a terminator, apply a confident correction in
        /// active mode, and remember the resulting segment for the double-Shift toggle.
        /// Returns true when the original punctuation keystroke must be suppressed.
        /// v0.15: the rule chain lives in CorrectionEngine.Plan(); this method builds the
        /// request, executes the returned plan via the corrector/segment and updates counters.</summary>
        private bool EvaluateAndMaybeCorrect(string layout, char punctuation, bool hasPunctuation,
                                            IntPtr hwnd, string processOverride, string separator,
                                            byte punctuationMod)
        {
            // v0.9: defensive re-check: Tab from a text box into a password box of the SAME
            // window can change the context while the word is already in the buffer.
            if (IsContextBlocked(hwnd, "auto-convert"))
            {
                _buffer.Reset();
                _segment.Invalidate();
                return false;
            }
            if (!_buffer.CanConvert)
            {
                // CanConvert is false only for an empty or a dropped buffer.  The dropped
                // buffer holds just a suffix (or nothing): recording that suffix would make
                // the toggle erase the wrong number of characters, so forget the segment.
                _segment.Invalidate();
                return false;
            }
            if (_buffer.StartLayout != null && _buffer.StartLayout != layout)
            {
                Logger.Write("reset: active layout changed mid-word (" + _buffer.StartLayout + " -> " + layout + ")");
                // Still record the text with the layout it was actually typed in.  A
                // punctuation keystroke was typed in the NEW layout: keep it in the literal
                // tail so the manual toggle does not convert it with the old-layout word.
                string mismatchTail = (hasPunctuation ? punctuation.ToString() : "") + separator;
                string mismatchLeadLayout;
                byte[] mismatchLeadMods;
                string mismatchLead = PunctuationLead(hwnd, Now(), out mismatchLeadLayout, out mismatchLeadMods);
                _segment.Record(hwnd, _buffer.Text, _buffer.StartLayout, mismatchTail, Now(),
                                mismatchLead, mismatchLeadLayout, _buffer.Mods, mismatchLeadMods);
                return false;
            }

            string leadLayout;
            byte[] leadMods;
            string lead = PunctuationLead(hwnd, Now(), out leadLayout, out leadMods);
            string bufferText = _buffer.Text;
            string proc = processOverride != null ? processOverride : ProcessNameForWindow(hwnd);

            // v0.15: the rule chain (pin -> substitutions -> domain -> stuck Shift -> detector)
            // lives in CorrectionEngine.Plan(); this method only executes the returned plan.
            CorrectionRequest request = new CorrectionRequest();
            request.Layout = layout;
            request.BufferText = bufferText;
            request.Lead = lead;
            request.LeadLayout = leadLayout;
            request.LeadMods = leadMods;
            request.Mods = _buffer.Mods;
            request.PunctuationMod = hasPunctuation ? punctuationMod : (byte)0;
            request.Punctuation = punctuation;
            request.HasPunctuation = hasPunctuation;
            request.Separator = separator;
            request.Hwnd = hwnd;
            request.ProcessName = proc;
            request.NowMs = Now();
            request.WordAfterDot = _wordAfterDot;
            request.PrevLatin = _dotPrevLatin;
            request.PinValid = _pinnedValid;
            request.PinText = _pinnedText;
            request.PinLayout = _pinnedLayout;
            request.PinHwnd = _pinnedHwnd;
            request.PinMs = _pinnedMs;
            request.Active = _config.Mode == AppConfig.ModeActive;
            request.LogDecisions = _config.LogDecisions;
            CorrectionPlan plan = _engine.Plan(request);

            // one-shot context: both the dot context and a valid pin are consumed by this terminator
            _wordAfterDot = false;
            _dotPrevLatin = false;
            if (_pinnedValid) ClearPin();

            if (plan.Action == CorrectionAction.Substitute)
            {
                if (!request.Active)
                {
                    _segment.Record(hwnd, plan.FinalText, plan.FinalLayout, separator, Now(), lead, leadLayout,
                                    plan.FinalMods, plan.RecordLeadMods);
                }
                else
                {
                    _corrector.Substitute(bufferText.Length, plan.SubstituteText, plan.SubstituteCursorBack);
                    SubstitutionsApplied++;
                    _segment.Invalidate();
                    Logger.Write("active " + plan.SubstituteInfo + " action=substitute backspaces=" + bufferText.Length);
                }
                return false;
            }
            if (plan.Action == CorrectionAction.Pinned)
            {
                PinnedSkips++;
                // keep the segment so a further double-Shift still toggles the same text
                _segment.Record(hwnd, plan.FinalText, plan.FinalLayout, separator, Now(), lead, leadLayout,
                                plan.FinalMods, plan.RecordLeadMods);
                return false;
            }
            Decisions++;
            if (plan.DomainRuleHit) DomainContextHits++;
            if (request.Active)
            {
                if (plan.Action == CorrectionAction.CaseFix)
                {
                    // v0.11: stuck Shift only -- the layout stays, only the case is reprinted.
                    // plan.FinalText includes the punctuation that the application itself will
                    // insert after this retype; plan.CaseFixed is what goes out here.
                    _corrector.Retype(bufferText.Length, plan.CaseFixed, layout);
                    CaseFixes++;
                    if (_config.LogDecisions)
                        Logger.Write("active " + plan.BaseInfo + " action=case-fix -> " + Quote(plan.FinalText)
                                     + " backspaces=" + bufferText.Length);
                }
                else if (plan.Action == CorrectionAction.Convert)
                {
                    _corrector.Retype(plan.Backspaces, plan.FinalText, plan.FinalLayout);
                    Corrections++;
                    Logger.Write("active " + plan.BaseInfo + " action=convert -> " + Quote(plan.FinalText)
                                 + " backspaces=" + plan.Backspaces + " targetLayout=" + plan.FinalLayout
                                 + (plan.LeadIncluded ? " lead=" + Quote(lead) : ""));
                }
            }
            // Remember what is now in the document: this is what the double-Shift toggle
            // will convert (and exactly revert) later.  Works in monitor mode too.
            // v0.8: also remember whether this was an AUTO-correction and what the user
            // had typed, so an immediate undo can teach the word (learnedWords).
            _segment.Record(hwnd, plan.FinalText, plan.FinalLayout, separator, Now(),
                            plan.LeadIncluded ? "" : lead, leadLayout,
                            plan.AutoConverted, plan.Typed, layout,
                            plan.FinalMods, plan.LeadIncluded ? null : plan.RecordLeadMods);
            // Suppress the original punctuation keystroke ONLY when we have already typed the
            // converted text ourselves (it includes the punctuation). Otherwise the keystroke
            // must reach the application, or the symbol would vanish (regression fixed in 0.7).
            // A pure case fix never suppresses the punctuation key: it is typed by the app.
            return plan.SuppressPunctuation;
        }

        // ------------------------------------------------------------------
        //  double Left Shift / Ctrl+Shift+F11 / tray: layout toggle of last segment
        // ------------------------------------------------------------------
        /// <summary>
        /// Leading punctuation (a quote, a bracket) typed immediately before the word that is
        /// being typed now. It is part of the same hand-typed run, so the double-Shift gesture
        /// converts it together with the word. Returns "" when there is no such run.
        /// </summary>
        private string PunctuationLead(IntPtr hwnd, long nowMs)
        {
            string ignoredLayout;
            return PunctuationLead(hwnd, nowMs, out ignoredLayout);
        }

        /// <summary>Same as above, but also returns the layout the leading punctuation was typed in.</summary>
        private string PunctuationLead(IntPtr hwnd, long nowMs, out string leadLayout)
        {
            byte[] ignored;
            return PunctuationLead(hwnd, nowMs, out leadLayout, out ignored);
        }

        /// <summary>v0.15.4: same as above, also returns the key modifier bits of the lead text.</summary>
        private string PunctuationLead(IntPtr hwnd, long nowMs, out string leadLayout, out byte[] leadMods)
        {
            leadLayout = null;
            leadMods = null;
            if (_buffer.IsEmpty || _buffer.StartedMs == 0) return "";
            string why;
            LastSegmentRecord seg = _segment.PeekEx(hwnd, nowMs, out why);
            if (seg == null) return "";
            if (!string.IsNullOrEmpty(seg.Separator)) return "";
            string text = seg.Text == null ? "" : seg.Text;
            if (text.Length == 0 || text.Length > 6) return "";
            if (HasLetters(text)) return "";
            if (seg.TimestampMs > _buffer.StartedMs) return "";
            if (_buffer.StartedMs - seg.TimestampMs > LeadWindowMs) return "";
            leadLayout = seg.Layout;
            leadMods = seg.Mods;
            return text;
        }

        private static bool HasLetters(string text)
        {
            if (text == null) return false;
            for (int i = 0; i < text.Length; i++)
                if (char.IsLetter(text[i])) return true;
            return false;
        }

        public bool ConvertLastWord()
        {
            return ToggleLastSegment(Native.GetForegroundWindow(), null);
        }

        internal bool ToggleLastSegment(IntPtr hwnd, string processOverride)
        {
            ClearDotContext();
            if (!_config.Enabled || !_config.DoubleShiftConvertEnabled)
            {
                Logger.Write("double-shift ignored: feature disabled");
                return false;
            }
            if (hwnd == IntPtr.Zero) return false;
            // v0.9: manual conversion is gated exactly like auto-conversion.
            if (IsContextBlocked(hwnd, "toggle"))
            {
                _buffer.Reset();
                _segment.Invalidate();
                ClearPin();
                return false;
            }
            if (IsGameForeground(hwnd, processOverride))
            {
                Logger.Write("double-shift ignored: game window");
                return false;
            }

            // (a) current, still incomplete word
            if (!_buffer.IsEmpty)
            {
                string layout = _buffer.StartLayout;
                if (layout == null || layout == LayoutMap.Unknown) layout = LayoutMap.ActiveLayout();
                if (layout == LayoutMap.Unknown || layout == null)
                {
                    Logger.Write("double-shift no-op: unknown layout for the current buffer");
                    return false;
                }
                // include leading punctuation typed right before this word (quote/bracket):
                // the whole hand-typed run must be converted by one gesture
                string leadLayout;
                byte[] leadMods;
                string lead = PunctuationLead(hwnd, Now(), out leadLayout, out leadMods);
                string text = lead + _buffer.Text;
                string target = LayoutMap.Other(layout);
                byte[] bufferMods = LayoutMap.NormalizeMods(_buffer.Text, _buffer.Mods);
                string converted = (lead.Length == 0 ? ""
                                    : LayoutMap.ConvertWithModifiers(lead, leadLayout ?? layout, target, leadMods))
                                   + LayoutMap.ConvertWithModifiers(_buffer.Text, layout, target, bufferMods);
                if (target == LayoutMap.Unknown || string.Equals(target, layout, StringComparison.Ordinal))
                {
                    Logger.Write("double-shift no-op: no other layout for '" + layout + "'");
                    return false;
                }
                if (converted == text)
                {
                    Logger.Write("double-shift no-op (buffer): conversion does not change the text "
                                 + Quote(text) + " in " + layout + " -> " + target
                                 + " (e.g. digits are layout-independent)");
                    return false;
                }
                if (text.Length > _config.MaxAutoRetypeLength)
                {
                    Logger.Write("double-shift no-op: buffer longer than maxAutoRetypeLength");
                    return false;
                }
                if (_config.Mode != AppConfig.ModeActive)
                {
                    Logger.Write("monitor double-shift: buffer " + Quote(text) + " layout=" + layout
                                 + " would-convert -> " + Quote(converted) + " target=" + target);
                    return false;
                }
                int backspaces = text.Length;
                _corrector.Retype(backspaces, converted, target);
                // The physical keys are the same in either layout, so the new buffer keeps
                // the same Shift/CapsLock modifier bits; toggling back reproduces the raw text.
                _buffer.SetText(converted, target, LayoutMap.ConcatMods(leadMods, bufferMods));
                _segment.Invalidate();
                // v0.11: the next terminator must not auto-convert this text back
                PinToggledText(converted, target, hwnd);
                Toggles++;
                Logger.Write("double-shift toggle (buffer): layout=" + layout + " -> " + target
                             + " " + Quote(text) + " -> " + Quote(converted) + " backspaces=" + backspaces
                             + (lead.Length > 0 ? " lead=" + Quote(lead) : "")
                             + " (pinned-by-user for " + (PinLifetimeMs / 1000) + " s)");
                return true;
            }

            // (b) last completed segment (word + separator)
            long now = Now();
            string why;
            LastSegmentRecord seg = _segment.PeekEx(hwnd, now, out why);
            if (seg == null)
            {
                Logger.Write("double-shift no-op: empty buffer and no usable last segment: " + why
                             + " (hwnd=" + hwnd.ToInt64().ToString("X") + ")");
                return false;
            }
            string segLayout = seg.Layout;
            string segTarget = LayoutMap.Other(segLayout);
            string segText = seg.Text == null ? "" : seg.Text;
            string segSeparator = seg.Separator == null ? "" : seg.Separator;
            // leading punctuation may have been typed in a different layout than the word
            string segLead = seg.LeadText == null ? "" : seg.LeadText;
            string segLeadLayout = seg.LeadLayout == null ? segLayout : seg.LeadLayout;
            byte[] segLeadMods = LayoutMap.NormalizeMods(segLead, seg.LeadMods);
            byte[] segMods = LayoutMap.NormalizeMods(segText, seg.Mods);
            string segLeadConverted = segLead.Length == 0 ? ""
                                    : LayoutMap.ConvertWithModifiers(segLead, segLeadLayout, segTarget, segLeadMods);
            string segConverted = segLeadConverted + LayoutMap.ConvertWithModifiers(segText, segLayout, segTarget, segMods);
            if (segTarget == LayoutMap.Unknown || string.Equals(segTarget, segLayout, StringComparison.Ordinal))
            {
                Logger.Write("double-shift no-op: no other layout for '" + segLayout + "'");
                return false;
            }
            if (segConverted == segLead + segText)
            {
                Logger.Write("double-shift no-op (segment): conversion does not change the text "
                             + Quote(segLead + segText) + " in " + segLayout + " -> " + segTarget
                             + " (e.g. digits/punctuation shared by both layouts)");
                return false;
            }
            string before = segLead + segText + segSeparator;
            string after = segConverted + segSeparator;
            int segBackspaces = segLead.Length + segText.Length + segSeparator.Length;
            // The limit guards the whole user-visible replacement: leading punctuation,
            // word and the accumulated literal tail are all erased by this gesture.
            if (segBackspaces > _config.MaxAutoRetypeLength)
            {
                Logger.Write("double-shift no-op: segment longer than maxAutoRetypeLength ("
                             + segBackspaces + " > " + _config.MaxAutoRetypeLength + ")");
                return false;
            }

            if (_config.Mode != AppConfig.ModeActive)
            {
                Logger.Write("monitor double-shift: segment " + Quote(before) + " layout=" + segLayout
                             + " would-convert -> " + Quote(after) + " target=" + segTarget
                             + " backspaces=" + segBackspaces);
                return false;
            }

            // v0.8: undoing an AUTO-correction with the gesture teaches the source word.
            // Only the segment path learns, only inside LearnWindowMs, and only when the
            // toggle actually returns to the layout the user originally typed in.
            bool learn = seg.AutoConverted
                         && _config.LearningEnabled
                         && !string.IsNullOrEmpty(seg.SourceText)
                         && string.Equals(segTarget, seg.SourceLayout, StringComparison.Ordinal)
                         && now - seg.TimestampMs >= 0
                         && now - seg.TimestampMs <= LearnWindowMs;

            _corrector.Retype(segBackspaces, after, segTarget);
            _segment.UpdateConverted(segConverted, segTarget, null, null, now,
                                     LayoutMap.ConcatMods(segLeadMods, segMods), null);
            _buffer.Reset();
            // v0.11: pin the text WITHOUT the separator -- if the user presses Enter/Tab
            // instead of typing a new word, that terminator must not convert it back
            PinToggledText(segConverted, segTarget, hwnd);
            Toggles++;
            Logger.Write("double-shift toggle (segment): layout=" + segLayout + " -> " + segTarget
                         + " " + Quote(before) + " -> " + Quote(after) + " backspaces=" + segBackspaces
                         + (learn ? " learn=" + Quote(seg.SourceText) : "")
                         + " (pinned-by-user for " + (PinLifetimeMs / 1000) + " s)");
            if (learn) LearnWord(seg.SourceText);
            return true;
        }

        /// <summary>v0.8: add the typed word to learnedWords so it is never auto-converted
        /// again; raises <see cref="WordLearned"/> so the tray app persists the config.</summary>
        /// <summary>Words shorter than this are never auto-learned: 1-2 letter "words" are
        /// almost always test noise (or a letter typed by accident) and learning them would
        /// silently disable conversion for a common short token.</summary>
        public const int MinLearnLength = 3;

        private void LearnWord(string sourceText)
        {
            if (!_config.LearningEnabled) return;
            string key = WordDictionary.Key(sourceText);
            if (key.Length == 0) return;
            if (key.Length < MinLearnLength)
            {
                Logger.Write("learn skipped: '" + key + "' is shorter than " + MinLearnLength
                             + " letters (add it to the user dictionary manually if needed)");
                return;
            }
            if (!_config.LearnWord(sourceText)) return;
            _detector.SyncFromConfig(_config);
            LearnedWords++;
            Logger.Write("learned: '" + key + "' will not be auto-converted again");
            Action<string> learnedHandler = WordLearned;
            if (learnedHandler != null)
            {
                string learnedKey = key;
                PostEvent(delegate
                {
                    try { learnedHandler(learnedKey); }
                    catch (Exception ex) { Logger.Error("word-learned", ex); }
                });
            }
        }

        public string ConvertSelection()
        {
            if (!HotkeysAllowed()) return null;
            IntPtr fg = Native.GetForegroundWindow();
            if (IsGameForeground(fg, null)) return null;
            string layout = LayoutMap.ActiveLayout();
            if (layout == LayoutMap.Unknown) return null;
            string error;
            string converted = _corrector.ConvertSelection(layout, out error);
            if (converted == null)
            {
                Logger.Write("hotkey convert-selection failed: " + error);
                return null;
            }
            _buffer.Reset();
            return converted;
        }

        // ------------------------------------------------------------------
        //  v0.12: cycle the case of the selected text (Ctrl+Shift+4 / tray item)
        // ------------------------------------------------------------------
        /// <summary>v0.12: cycle the case of the focused application's selection
        /// (Lower -> Title -> Upper -> Lower).  The selection I/O is injected
        /// (ISelectionAccessor): the tray app passes ClipboardSelectionAccessor, --selftest
        /// passes a fake, so the tests never touch the real clipboard or synthesize input.
        /// Returns the new text, or null when nothing changed (no selection, no letters,
        /// hotkeys not allowed in this mode, game/password window, or the write failed).</summary>
        public string CycleSelectionCase(ISelectionAccessor accessor)
        {
            return CycleSelectionCase(accessor, Native.GetForegroundWindow(), null);
        }

        /// <summary>Test/script friendly overload with an explicit window/process.</summary>
        internal string CycleSelectionCase(ISelectionAccessor accessor, IntPtr hwnd, string processOverride)
        {
            if (!HotkeysAllowed())
            {
                Logger.Write("cycle-case ignored: hotkeys are not allowed (mode=" + _config.Mode
                             + ", allowHotkeysInMonitor=" + _config.AllowHotkeysInMonitor + ")");
                return null;
            }
            if (accessor == null)
            {
                Logger.Write("cycle-case: no selection accessor");
                return null;
            }
            if (hwnd == IntPtr.Zero)
            {
                Logger.Write("cycle-case: no focused window");
                return null;
            }
            if (IsGameForeground(hwnd, processOverride))
            {
                Logger.Write("cycle-case ignored: game window");
                return null;
            }
            // v0.9/v0.12: the same context gating as auto-conversion -- never touch a
            // password field (and, with gating=full, a non-editable control).
            if (IsContextBlocked(hwnd, "cycle-case"))
            {
                Logger.Write("cycle-case blocked: password field or non-editable control");
                return null;
            }
            string error;
            string selection = accessor.Read(out error);
            if (selection == null)
            {
                Logger.Write("cycle-case: no selection (" + (error == null ? "empty selection" : error) + ")");
                return null;
            }
            if (!CaseCycler.HasLetters(selection))
            {
                Logger.Write("cycle-case: the selection has no letters, nothing to change");
                return null;
            }
            string next = CaseCycler.Next(selection);
            if (string.Equals(next, selection, StringComparison.Ordinal))
            {
                Logger.Write("cycle-case: no case change for " + Quote(selection));
                return null;
            }
            if (!accessor.Write(next, out error))
            {
                Logger.Write("cycle-case: could not replace the selection ("
                             + (error == null ? "unknown error" : error) + ")");
                return null;
            }
            _buffer.Reset();
            _segment.Invalidate();
            ClearPin();
            CaseCycles++;
            Logger.Write("cycle-case: " + Quote(selection) + " -> " + Quote(next)
                         + " from=" + CaseCycler.StateName(CaseCycler.Detect(selection))
                         + " to=" + CaseCycler.StateName(CaseCycler.Detect(next)));
            return next;
        }

        // ------------------------------------------------------------------
        //  v0.11: add a word to the user dictionary (Ctrl+Shift+3 / tray item)
        // ------------------------------------------------------------------
        /// <summary>v0.11: add the selected text (or, when nothing is selected, the last
        /// completed word) to userWords so it is never auto-converted again. The selection
        /// source is injected: the tray app passes a Ctrl+C/clipboard reader, --selftest
        /// passes a plain delegate, so the tests never touch the real clipboard. Returns the
        /// normalized word that was added, or null when nothing was added (empty selection,
        /// nothing remembered, duplicate, disabled, or hotkeys not allowed in this mode).</summary>
        public string AddWordToDictionary(Func<string> selectionProvider)
        {
            return AddWordToDictionary(selectionProvider, Native.GetForegroundWindow());
        }

        /// <summary>Test/script friendly overload: the last-word fallback uses an explicit hwnd.</summary>
        internal string AddWordToDictionary(Func<string> selectionProvider, IntPtr hwnd)
        {
            if (!_config.Enabled)
            {
                Logger.Write("add-word ignored: KeyFlow is disabled");
                return null;
            }
            if (!HotkeysAllowed())
            {
                Logger.Write("add-word ignored: hotkeys are not allowed (mode=" + _config.Mode
                             + ", allowHotkeysInMonitor=" + _config.AllowHotkeysInMonitor + ")");
                return null;
            }
            string source = null;
            if (selectionProvider != null)
            {
                try { source = selectionProvider(); }
                catch (Exception ex) { Logger.Error("add-word-selection", ex); }
            }
            string word = WordDictionary.Key(source);
            if (word.Length == 0)
            {
                long now = Now();
                string why;
                LastSegmentRecord seg = _segment.PeekEx(hwnd, now, out why);
                if (seg != null)
                {
                    source = seg.Text;
                    word = WordDictionary.Key(source);
                    Logger.Write("add-word: nothing is selected, using the last completed word");
                }
                else
                {
                    Logger.Write("add-word: nothing is selected and there is no usable last word (" + why
                                 + "), nothing to add");
                }
            }
            if (word.Length == 0) return null;
            if (word.Length > WordDictionary.MaxWordLength)
            {
                Logger.Write("add-word: '" + word + "' is longer than " + WordDictionary.MaxWordLength + " characters");
                return null;
            }
            if (_config.IsUserListed(word))
            {
                Logger.Write("add-word: '" + word + "' is already protected (userWords/learnedWords)");
                return null;
            }
            if (_config.UserWords.Count >= WordDictionary.MaxUserWords)
            {
                Logger.Write("add-word: userWords is full (" + WordDictionary.MaxUserWords + " entries)");
                return null;
            }
            _config.UserWords.Add(word);
            _config.Normalize();
            _detector.SyncFromConfig(_config);
            Logger.Write("added to dictionary: '" + word + "'");
            Action<string> addedHandler = WordAddedToDictionary;
            if (addedHandler != null)
            {
                string addedWord = word;
                PostEvent(delegate
                {
                    try { addedHandler(addedWord); }
                    catch (Exception ex) { Logger.Error("word-added", ex); }
                });
            }
            return word;
        }

        private bool HotkeysAllowed()
        {
            if (!_config.Enabled || !_config.HotkeysEnabled) return false;
            if (_config.Mode == AppConfig.ModeActive) return true;
            return _config.AllowHotkeysInMonitor;
        }

        // ------------------------------------------------------------------
        //  game detection (v0.2, unchanged)
        // ------------------------------------------------------------------
        private bool IsGameForeground(IntPtr hwnd, string processOverride)
        {
            string proc, reason;
            return _foreground.IsGameForeground(hwnd, processOverride, out proc, out reason);
        }

        private bool IsGameForeground(IntPtr hwnd, string processOverride, out string proc, out string reason)
        {
            return _foreground.IsGameForeground(hwnd, processOverride, out proc, out reason);
        }

        // ------------------------------------------------------------------
        //  focus / mouse tracking (timer driven; avoids a second global hook)
        // ------------------------------------------------------------------
        public void CheckFocusAndMouse()
        {
            try
            {
                IntPtr fg = Native.GetForegroundWindow();
                if (fg != _lastForeground)
                {
                    _lastForeground = fg;
                    NotifyFocusChanged();
                    string proc = ProcessNameForWindow(fg);
                    if (proc != null && !string.Equals(proc, Process.GetCurrentProcess().ProcessName + ".exe", StringComparison.OrdinalIgnoreCase))
                        _lastExternalProcess = proc;
                }
                bool down = Native.IsDown(0x01) || Native.IsDown(0x02) || Native.IsDown(0x04); // L/R/M button
                if (down && !_mouseWasDown) NotifyMouseClick();
                _mouseWasDown = down;

                // v0.5: fully unload the hook while a game is in focus (rate-limited)
                EvaluateForeground(fg, null);

                // v0.9: refresh the UIA snapshot for the foreground window (~200 ms).
                // UI/timer thread only: the probe may block up to uiaTimeoutMs, the hook
                // never calls it.
                RefreshContextSnapshot(fg);
            }
            catch (Exception ex) { Logger.Error("focus-check", ex); }
        }

        // ------------------------------------------------------------------
        //  v0.9: UI Automation context snapshot -- now in ForegroundMonitor (v0.15)
        // ------------------------------------------------------------------
        /// <summary>Timer entry point: refresh the cached UIA snapshot for the foreground
        /// window (rate-limited). The implementation lives in ForegroundMonitor; the hook
        /// never calls the probe, it only reads the published snapshot.</summary>
        internal bool RefreshContextSnapshot(IntPtr hwnd, long nowMs)
        {
            return _foreground.RefreshContextSnapshot(hwnd, nowMs);
        }

        /// <summary>Timer convenience overload (uses the pipeline clock).</summary>
        internal void RefreshContextSnapshot(IntPtr hwnd)
        {
            _foreground.RefreshContextSnapshot(hwnd, Now());
        }

        private void ResetContextSnapshot()
        {
            _foreground.ResetContextSnapshot();
        }

        /// <summary>True when the published UIA snapshot forbids conversion for hwnd.</summary>
        private bool IsContextBlocked(IntPtr hwnd, string where)
        {
            return _foreground.IsContextBlocked(hwnd, where);
        }

        /// <summary>Context changed (focus): the remembered segment is no longer convertible.</summary>
        internal void NotifyFocusChanged()
        {
            ClearDotContext();
            if (!_buffer.IsEmpty || _pinnedValid)
                Logger.Write("state reset: focus changed (buffer=" + Quote(_buffer.Text)
                             + " pin=" + _pinnedValid + ")");
            _foreground.ClearProcessCache();
            _buffer.Reset();
            _segment.Invalidate();
            _pendingToggle = false;
            ClearPin();
            ResetContextSnapshot();
        }

        /// <summary>Mouse click may have moved the caret: invalidate the remembered segment.</summary>
        internal void NotifyMouseClick()
        {
            ClearDotContext();
            if (!_buffer.IsEmpty || _pinnedValid)
                Logger.Write("state reset: mouse click (buffer=" + Quote(_buffer.Text)
                             + " pin=" + _pinnedValid + ")");
            _buffer.Reset();
            _segment.Invalidate();
            _pendingToggle = false;
            ClearPin();
        }

        internal LastSegmentRecord PeekSegment(IntPtr hwnd, long nowMs)
        {
            return _segment.Peek(hwnd, nowMs);
        }

        // ------------------------------------------------------------------
        private bool IsSelfOrExcluded(IntPtr hwnd, string processOverride)
        {
            string proc = processOverride != null ? processOverride : ProcessNameForWindow(hwnd);
            if (proc == null) return false;
            if (string.Equals(proc, Process.GetCurrentProcess().ProcessName + ".exe", StringComparison.OrdinalIgnoreCase))
                return true;
            return _config.IsExcluded(proc);
        }

        private string ProcessNameForWindow(IntPtr hwnd)
        {
            return _foreground.ProcessNameForWindow(hwnd);
        }

        private static bool IsModifierKey(int vk)
        {
            return vk == Native.VK_SHIFT || vk == Native.VK_LSHIFT || vk == Native.VK_RSHIFT ||
                   vk == Native.VK_CONTROL || vk == Native.VK_LCONTROL || vk == Native.VK_RCONTROL ||
                   vk == Native.VK_MENU || vk == Native.VK_LMENU || vk == Native.VK_RMENU ||
                   vk == Native.VK_LWIN || vk == Native.VK_RWIN || vk == Native.VK_CAPITAL;
        }

        private static bool IsNavigationKey(int vk)
        {
            return vk == Native.VK_LEFT || vk == Native.VK_RIGHT || vk == Native.VK_UP || vk == Native.VK_DOWN ||
                   vk == Native.VK_HOME || vk == Native.VK_END || vk == Native.VK_PRIOR || vk == Native.VK_NEXT ||
                   vk == Native.VK_INSERT || vk == Native.VK_DELETE;
        }

        private static bool IsAnyDown(params int[] keys)
        {
            for (int i = 0; i < keys.Length; i++)
                if (Native.IsDown(keys[i])) return true;
            return false;
        }

        private static string Quote(string s)
        {
            return "\"" + (s == null ? "" : s) + "\"";
        }
    }
}
