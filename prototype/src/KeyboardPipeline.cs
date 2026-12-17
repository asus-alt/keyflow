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
        private readonly ITextCorrector _corrector;
        private readonly Func<long> _clock;
        private readonly LastSegmentManager _segment = new LastSegmentManager();
        private readonly DoubleShiftDetector _doubleShift;
        private readonly GameDetector _game;
        private readonly WordBuffer _buffer = new WordBuffer();
        private readonly Dictionary<uint, string> _processNames = new Dictionary<uint, string>();
        private readonly IKeyboardHook _hookHost;
        private bool _gameInFocus;
        private long _lastHookStateChangeMs;
        private string _lastGameProcess;
        private IntPtr _lastForeground = IntPtr.Zero;
        private string _lastExternalProcess;
        private bool _mouseWasDown;
        private bool _disposed;

        // ---- v0.9: UI Automation context snapshot (timer writes, hook reads) ----
        /// <summary>How often the polling timer refreshes the UIA snapshot (~200 ms).</summary>
        public const long ContextRefreshMs = 200;
        private readonly IContextProbe _contextProbe;
        /// <summary>Last published snapshot; the hook reads this reference in O(1).</summary>
        private ContextInfo _contextSnapshot;
        private IntPtr _contextHwnd = IntPtr.Zero;
        private bool _contextValid;
        private long _contextUpdatedMs;
        private IntPtr _uiaBlockedHwnd = IntPtr.Zero;
        private string _uiaBlockedReason;
        /// <summary>Number of (window, reason) context-block transitions logged.</summary>
        public long ContextBlocks;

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
            _corrector = corrector ?? new Win32Corrector();
            _clock = clock != null ? clock : new Func<long>(SystemClock);
            _doubleShift = new DoubleShiftDetector(config.DoubleShiftWindowMs);
            _game = game != null ? game : new GameDetector(config, new Win32WindowProbe());
            _hookHost = hook != null ? hook : new Win32KeyboardHook(new Native.LowLevelKeyboardProc(HookProc));
            _contextProbe = contextProbe != null ? contextProbe : UiaContext.CreateDefaultProbe(_config);
            ApplyRuntimeConfig();
            _detector.SyncFromConfig(_config);
        }

        private static long SystemClock()
        {
            return (long)Environment.TickCount;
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
        public GameDetector Games { get { return _game; } }
        public string CurrentBuffer { get { return _buffer.Text; } }
        public string CurrentBufferLayout { get { return _buffer.StartLayout; } }
        public string LastExternalProcessName { get { return _lastExternalProcess; } }
        /// <summary>v0.9: the UIA context probe (a fake in --selftest).</summary>
        public IContextProbe ContextProbe { get { return _contextProbe; } }
        /// <summary>v0.9: last published UIA snapshot (test/diagnostics; may be null).</summary>
        internal ContextInfo ContextSnapshot { get { return _contextSnapshot; } }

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
                ClearPin();
                ClearDotContext();
                return false;
            }
            if (IsGameForeground(hwnd, processOverride))
            {
                _buffer.Reset();
                ClearPin();
                ClearDotContext();
                return false;
            }
            if (IsSelfOrExcluded(hwnd, processOverride))
            {
                _buffer.Reset();
                ClearPin();
                ClearDotContext();
                return false;
            }

            if (vk == Native.VK_SPACE || vk == Native.VK_RETURN || vk == Native.VK_TAB)
            {
                if (!_buffer.IsEmpty)
                {
                    string separator = vk == Native.VK_SPACE ? " " : (vk == Native.VK_RETURN ? "\r" : "\t");
                    EvaluateAndMaybeCorrect(layout, '\0', false, hwnd, processOverride, separator);
                    _dotPendingMs = 0;
                }
                else ClearPin(); // any other terminator also drops the manual-toggle pin
                _dotPendingMs = 0; // a space/Enter ends the "after the dot" domain context too
                _buffer.Reset();
                return false;
            }

            char ch = LayoutMap.CharForVk(vk, shift, caps, layout);
            if (ch == '\0')
            {
                _buffer.Reset(); // unmodelled key (F-key, numpad, IME, ...)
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
                _buffer.Append(ch, layout);
                return false;
            }

            // punctuation
            if (!_buffer.IsEmpty)
            {
                // optional soft terminator, evaluated together with the word so that e.g.
                // an EN-layout '&' typed for a RU '?' is converted too
                if (_config.EvaluateOnPunctuation)
                {
                    bool suppressed = EvaluateAndMaybeCorrect(layout, ch, true, hwnd, processOverride, "");
                    _buffer.Reset();
                    if (ch == '.') _dotPendingMs = nowMs; else _dotPendingMs = 0;
                    _wordAfterDot = false;
                    return suppressed;
                }
                _buffer.Reset();
                _dotPendingMs = (ch == '.') ? nowMs : 0;
                _wordAfterDot = false;
                return false;
            }
            // Empty buffer: the punctuation starts a run. Remember it (and any punctuation
            // typed right after it) as the last segment so the double-Shift gesture can
            // toggle it later ("&" in EN <-> "?" in RU) and convert it together with the
            // word that follows (a quote typed before the word is part of the same run).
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
            _segment.Record(hwnd, leadText, leadLayout, "", leadNow);
            _dotPendingMs = 0;
            _wordAfterDot = false;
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
        }

        /// <summary>Evaluate the buffered word on a terminator, apply a confident correction in
        /// active mode, and remember the resulting segment for the double-Shift toggle.
        /// Returns true when the original punctuation keystroke must be suppressed.</summary>
        private bool EvaluateAndMaybeCorrect(string layout, char punctuation, bool hasPunctuation,
                                            IntPtr hwnd, string processOverride, string separator)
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
                // Defensive: the buffer was dropped (overflow) or is otherwise not
                // convertible. Record whatever remains so the toggle does not silently
                // lose the last text segment.
                _segment.Record(hwnd, _buffer.Text, _buffer.StartLayout ?? layout, separator, Now(),
                                PunctuationLead(hwnd, Now()), layout);
                return false;
            }
            if (_buffer.StartLayout != null && _buffer.StartLayout != layout)
            {
                Logger.Write("reset: active layout changed mid-word (" + _buffer.StartLayout + " -> " + layout + ")");
                // Still record the text with the layout it was actually typed in.
                _segment.Record(hwnd, _buffer.Text, _buffer.StartLayout, separator, Now(),
                                PunctuationLead(hwnd, Now()), layout);
                return false;
            }

            string leadLayout;
            string lead = PunctuationLead(hwnd, Now(), out leadLayout);

            // ---- v0.11: stuck Shift ("SLovo" -> "Slovo"), ALWAYS before the layout decision.
            // The case fix is decided against the CURRENT layout's 30k dictionary (the word is
            // not reprinted blindly); the layout conversion below then converts the already
            // case-fixed text, so one retype can carry both changes.  The other order would
            // have to decide the case against the OTHER layout's dictionary and would retype
            // twice.  Covered by --selftest ("case fix + layout conversion in one plan"). ----
            string bufferText = _buffer.Text;
            string caseFixed = null;
            if (_config.FixStuckShift && bufferText.Length > 0)
                caseFixed = StuckShift.Suggest(bufferText, layout, _detector.IsKnownWord);
            string typedCore = caseFixed != null ? caseFixed : bufferText;
            string typed = hasPunctuation ? typedCore + punctuation : typedCore;

            // ---- v0.11: pinned-by-user. A manual double-Shift toggle pins its result for
            // 10 s; the very next terminator that evaluates exactly the toggled text in the
            // same window must NOT auto-convert it again (the detector would re-apply the same
            // wrong verdict -- the reported bug: toggle "next" -> "tuche", press Enter, and the
            // word was converted back to "next"). One-shot: any terminator consumes the pin. ----
            if (_pinnedValid)
            {
                long pinAge = Now() - _pinnedMs;
                bool pinned = hwnd == _pinnedHwnd && pinAge >= 0 && pinAge <= PinLifetimeMs
                              && string.Equals(typed, _pinnedText, StringComparison.Ordinal);
                ClearPin();
                if (pinned)
                {
                    PinnedSkips++;
                    if (_config.LogDecisions)
                        Logger.Write("auto-conversion skipped: the word was toggled manually (pinned-by-user)"
                                     + " typed=" + Quote(typed) + " layout=" + layout);
                    // keep the segment so a further double-Shift still toggles the same text
                    _segment.Record(hwnd, typed, layout, separator, Now(), lead, layout);
                    return false;
                }
            }

            // ---- v0.12: substitutions (text expansion). An explicit user template is checked
            // BEFORE the stuck-Shift fix and the statistical layout decision: if a rule matches,
            // the template wins and the word is never layout-converted.  The trigger is matched
            // against the RAW typed buffer, so the case fix cannot change what the user typed.
            // Triggers are single words (the word buffer holds one word); the terminator
            // keystroke itself is not consumed, so the trailing space/punctuation still lands. ----
            if (_config.SubstitutionsEnabled && bufferText.Length > 0)
            {
                SubstitutionRule substituteRule = Substitutions.FindMatch(_config.SubstitutionRules, bufferText);
                if (substituteRule != null)
                {
                    SubstitutionResult substitute = Substitutions.Apply(substituteRule, _config.SubstitutionMarker);
                    string substituteProc = processOverride != null ? processOverride : ProcessNameForWindow(hwnd);
                    string substituteInfo = "app=" + (substituteProc == null ? "?" : substituteProc)
                                          + " layout=" + layout + " typed=" + Quote(bufferText)
                                          + " trigger=" + Quote(substituteRule.Trigger)
                                          + " replacement=" + Quote(substitute.Text)
                                          + " cursorBack=" + substitute.CursorBack;
                    if (_config.Mode != AppConfig.ModeActive)
                    {
                        if (_config.LogDecisions)
                            Logger.Write("monitor " + substituteInfo + " action=would-substitute");
                        _segment.Record(hwnd, typed, layout, separator, Now(), lead, layout);
                    }
                    else
                    {
                        _corrector.Substitute(bufferText.Length, substitute.Text, substitute.CursorBack);
                        SubstitutionsApplied++;
                        // The template is not a layout-typed word: a double-Shift gesture must
                        // not convert it back (the caret may even sit inside it after a marker).
                        _segment.Invalidate();
                        Logger.Write("active " + substituteInfo + " action=substitute backspaces=" + bufferText.Length);
                    }
                    // the punctuation/terminator keystroke is still typed by the application
                    return false;
                }
            }

            // ---- v0.14: domain suffix after a dot ("reg.ru" must stay "reg.ru", not "reg.\u043a\u0433").
            // The word before the dot was evaluated together with it ("reg."), so the last segment
            // ends with '.' and has no separator; the current word started right after it.
            // If the token (without trailing punctuation / case fix) is already a TLD -> keep;
            // if the OTHER layout gives a TLD (typing r-u in the RU layout gives "\u043a\u0433") -> convert. ----
            Decision d = null;
            string domainText = _buffer.Text;
            bool afterDot = _wordAfterDot;
            _wordAfterDot = false;
            if (afterDot && DomainSuffix.LooksLikeSuffix(domainText))
            {
                string domainLower = domainText.ToLowerInvariant();
                string domainOther = LayoutMap.Other(layout);
                string domainConverted = LayoutMap.Convert(domainText, layout, domainOther);
                if (DomainSuffix.IsTld(domainLower))
                {
                    d = new Decision();
                    d.Convert = false;
                    d.Typed = typed;
                    d.Converted = domainConverted;
                    d.Layout = layout;
                    d.TargetLayout = domainOther;
                    d.Diff = 0;
                    d.Letters = LayoutMap.LetterCount(typed, layout);
                    d.Reason = "domain-tld";
                }
                else if (!string.Equals(domainConverted, domainText, StringComparison.Ordinal)
                         && DomainSuffix.IsTld(domainConverted.ToLowerInvariant()))
                {
                    d = new Decision();
                    d.Convert = true;
                    d.Typed = typed;
                    d.Converted = domainConverted;
                    d.Layout = layout;
                    d.TargetLayout = domainOther;
                    d.Diff = 0;
                    d.Letters = LayoutMap.LetterCount(typed, layout);
                    d.Reason = "domain-tld-convert";
                }
            }
            if (d == null) d = _detector.Decide(typed, layout);
            else DomainContextHits++;
            Decisions++;
            string proc = processOverride != null ? processOverride : ProcessNameForWindow(hwnd);
            string caseInfo = caseFixed == null ? ""
                            : " case-fixed=" + Quote(bufferText) + "->" + Quote(caseFixed);
            string baseInfo = "app=" + (proc == null ? "?" : proc) + " layout=" + layout
                            + " typed=" + Quote(typed) + " diff=" + d.Diff.ToString("0.00")
                            + " letters=" + d.Letters + " reason=" + d.Reason + caseInfo;

            string finalText = typed;
            string finalLayout = layout;
            bool autoConverted = false;
            bool suppressPunctuation = false;
            bool leadIncluded = false;

            bool active = _config.Mode == AppConfig.ModeActive;
            if (!active)
            {
                if (_config.LogDecisions)
                    Logger.Write("monitor " + baseInfo + " action=" + (d.Convert ? "would-convert -> " + Quote(d.Converted) : "keep"));
            }
            else if (!d.Convert)
            {
                // v0.11: stuck Shift only -- the layout stays, only the case is reprinted.
                if (caseFixed != null && bufferText.Length <= _config.MaxAutoRetypeLength)
                {
                    _corrector.Retype(bufferText.Length, caseFixed, layout);
                    CaseFixes++;
                    if (_config.LogDecisions)
                        Logger.Write("active " + baseInfo + " action=case-fix -> " + Quote(caseFixed)
                                     + " backspaces=" + bufferText.Length);
                }
                else if (_config.LogDecisions) Logger.Write("active " + baseInfo + " action=keep");
            }
            else if (lead.Length + typed.Length > _config.MaxAutoRetypeLength)
            {
                if (_config.LogDecisions)
                    Logger.Write("active " + baseInfo + " action=skip-too-long (" + typed.Length + " > " + _config.MaxAutoRetypeLength + ")");
            }
            else
            {
                // The application currently holds [leading punctuation +] _buffer.Text (the
                // punctuation keystroke has not reached it yet). Replace that whole prefix with
                // the converted text: a leading symbol may itself be a shifted letter of the
                // other layout (e.g. '>' physically is RU 'Ю'), so it must be converted too.
                string leadConverted = lead.Length == 0 ? ""
                                     : LayoutMap.Convert(lead, leadLayout ?? layout, d.TargetLayout);
                int backspaces = lead.Length + _buffer.Length;
                _corrector.Retype(backspaces, leadConverted + d.Converted, d.TargetLayout);
                Corrections++;
                autoConverted = true;
                suppressPunctuation = hasPunctuation;
                leadIncluded = lead.Length > 0;
                finalText = leadConverted + d.Converted;
                finalLayout = d.TargetLayout;
                Logger.Write("active " + baseInfo + " action=convert -> " + Quote(finalText)
                             + " backspaces=" + backspaces + " targetLayout=" + d.TargetLayout
                             + (leadIncluded ? " lead=" + Quote(lead) : ""));
            }

            // Remember what is now in the document: this is what the double-Shift toggle
            // will convert (and exactly revert) later.  Works in monitor mode too.
            // v0.8: also remember whether this was an AUTO-correction and what the user
            // had typed, so an immediate undo can teach the word (learnedWords).
            _segment.Record(hwnd, finalText, finalLayout, separator, Now(),
                            leadIncluded ? "" : lead, layout,
                            autoConverted, typed, layout);
            // Suppress the original punctuation keystroke ONLY when we have already typed the
            // converted text ourselves (it includes the punctuation). Otherwise the keystroke
            // must reach the application, or the symbol would vanish (regression fixed in 0.7).
            // A pure case fix never suppresses the punctuation key: it is typed by the app.
            return suppressPunctuation;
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
            leadLayout = null;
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
                string lead = PunctuationLead(hwnd, Now(), out leadLayout);
                string text = lead + _buffer.Text;
                string target = LayoutMap.Other(layout);
                string converted = (lead.Length == 0 ? ""
                                    : LayoutMap.Convert(lead, leadLayout ?? layout, target))
                                   + LayoutMap.Convert(_buffer.Text, layout, target);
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
                _buffer.SetText(converted, target);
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
            string segLeadConverted = segLead.Length == 0 ? ""
                                    : LayoutMap.Convert(segLead, segLeadLayout, segTarget);
            string segConverted = segLeadConverted + LayoutMap.Convert(segText, segLayout, segTarget);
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
            if (segLead.Length + segText.Length > _config.MaxAutoRetypeLength)
            {
                Logger.Write("double-shift no-op: segment longer than maxAutoRetypeLength");
                return false;
            }

            string before = segLead + segText + segSeparator;
            string after = segConverted + segSeparator;
            int segBackspaces = segLead.Length + segText.Length + segSeparator.Length;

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
            _segment.UpdateConverted(segConverted, segTarget, now);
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
            if (WordLearned != null)
            {
                try { WordLearned(key); }
                catch (Exception ex) { Logger.Error("word-learned", ex); }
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
            if (WordAddedToDictionary != null)
            {
                try { WordAddedToDictionary(word); }
                catch (Exception ex) { Logger.Error("word-added", ex); }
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
            return IsGameForeground(hwnd, processOverride, out proc, out reason);
        }

        private bool IsGameForeground(IntPtr hwnd, string processOverride, out string proc, out string reason)
        {
            proc = processOverride != null ? processOverride : ProcessNameForWindow(hwnd);
            reason = null;
            if (!_config.GameAutoDetect || proc == null) return false;
            if (!_game.IsGame(hwnd, proc, out reason)) return false;
            if (_game.ShouldLogOnce(proc))
            {
                Logger.Write("game detected: app=" + proc + " reason=" + reason
                             + " -> auto-correction skipped for this app");
            }
            return true;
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
        //  v0.9: UI Automation context snapshot (timer writes, hook reads)
        // ------------------------------------------------------------------
        /// <summary>Timer entry point: refresh the cached UIA snapshot for the foreground
        /// window, rate-limited to ContextRefreshMs. Returns true when the probe was asked.
        /// NEVER call this from the hook thread (the probe may block up to uiaTimeoutMs).</summary>
        internal bool RefreshContextSnapshot(IntPtr hwnd, long nowMs)
        {
            if (!_config.Enabled) return false;   // nothing is converted while disabled
            if (!_config.UiaEnabled) return false;
            if (string.Equals(_config.UiaGating, AppConfig.UiaGatingOff, StringComparison.Ordinal)) return false;
            if (hwnd == IntPtr.Zero) return false;
            if (_contextValid && hwnd == _contextHwnd && nowMs - _contextUpdatedMs >= 0
                && nowMs - _contextUpdatedMs < ContextRefreshMs)
                return false;
            ContextInfo info;
            try { info = _contextProbe.Get(hwnd); }
            catch (Exception ex)
            {
                Logger.Error("uia-probe", ex);
                info = ContextInfo.Unavailable("probe exception");
            }
            if (info == null) info = ContextInfo.Unavailable("probe returned null");
            // Publish: the ContextInfo object is fully built first, then the reference is
            // replaced. A racing hook reader therefore sees either the old or the new
            // snapshot; a half-updated (hwnd mismatch) state is treated as unavailable.
            _contextSnapshot = info;
            _contextHwnd = hwnd;
            _contextUpdatedMs = nowMs;
            _contextValid = true;
            return true;
        }

        /// <summary>Timer convenience overload (uses the pipeline clock).</summary>
        internal void RefreshContextSnapshot(IntPtr hwnd)
        {
            RefreshContextSnapshot(hwnd, Now());
        }

        private void ResetContextSnapshot()
        {
            _contextSnapshot = null;
            _contextHwnd = IntPtr.Zero;
            _contextValid = false;
            _contextUpdatedMs = 0;
            _uiaBlockedHwnd = IntPtr.Zero;
            _uiaBlockedReason = null;
        }

        /// <summary>True when the published UIA snapshot forbids conversion for hwnd.
        /// O(1) and lock-free for the hook: it only reads the snapshot, NEVER UIA.</summary>
        private bool IsContextBlocked(IntPtr hwnd, string where)
        {
            if (!_config.Enabled) return false;
            if (!_config.UiaEnabled) return false;
            string gating = _config.UiaGating;
            if (gating == AppConfig.UiaGatingOff) return false;
            ContextInfo info = _contextSnapshot;
            if (info == null || !_contextValid || hwnd != _contextHwnd) return false;
            if (!info.Available) return false; // fallback: exact pre-0.9 behavior
            string reason = null;
            if (info.IsPassword) reason = "password field";
            else if (gating == AppConfig.UiaGatingFull && !info.IsEditable) reason = "non-editable control";
            if (reason == null) return false;
            LogContextBlock(hwnd, info, reason, where);
            return true;
        }

        /// <summary>One log line per (window, reason) transition: typing in a password field
        /// must not flood the log. Also feeds the ContextBlocks counter.</summary>
        private void LogContextBlock(IntPtr hwnd, ContextInfo info, string reason, string where)
        {
            if (_uiaBlockedHwnd == hwnd && string.Equals(_uiaBlockedReason, reason, StringComparison.Ordinal))
                return;
            _uiaBlockedHwnd = hwnd;
            _uiaBlockedReason = reason;
            ContextBlocks++;
            Logger.Write("uia: conversion blocked (" + reason + ") hwnd=" + hwnd.ToInt64().ToString("X")
                + " control=" + (info.ControlTypeName == null ? "?" : info.ControlTypeName)
                + " framework=" + (info.FrameworkId == null ? "?" : info.FrameworkId)
                + " at " + where
                + (info.Reason == null ? "" : " probe=" + info.Reason));
        }

        /// <summary>Context changed (focus): the remembered segment is no longer convertible.</summary>
        internal void NotifyFocusChanged()
        {
            ClearDotContext();
            if (!_buffer.IsEmpty || _pinnedValid)
                Logger.Write("state reset: focus changed (buffer=" + Quote(_buffer.Text)
                             + " pin=" + _pinnedValid + ")");
            _processNames.Clear();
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
            if (hwnd == IntPtr.Zero) return null;
            uint pid;
            Native.GetWindowThreadProcessId(hwnd, out pid);
            if (pid == 0) return null;
            string name;
            if (_processNames.TryGetValue(pid, out name)) return name;
            try
            {
                using (Process p = Process.GetProcessById((int)pid))
                {
                    name = p.ProcessName + ".exe";
                }
            }
            catch { name = null; }
            if (name != null && _processNames.Count < 512) _processNames[pid] = name;
            return name;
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
