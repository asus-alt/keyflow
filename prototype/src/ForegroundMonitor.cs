// ForegroundMonitor.cs -- v0.15: everything the pipeline needs to know about the
// foreground window, extracted from the 1500-line KeyboardPipeline:
//   * game detection (GameDetector) and the per-process-name cache;
//   * the UI Automation context snapshot (written by the polling timer, read in O(1)
//     by the keyboard hook), including the rate limit and the block log;
//   * process names of foreground windows.
// The keyboard hook only ever reads already-published fields here: it never calls UIA.
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace KeyFlow
{
    public sealed class ForegroundMonitor : IDisposable
    {
        private readonly AppConfig _config;
        private readonly GameDetector _game;
        private readonly IContextProbe _contextProbe;
        private readonly Dictionary<uint, string> _processNames = new Dictionary<uint, string>();

        /// <summary>How often the polling timer refreshes the UIA snapshot (~200 ms).</summary>
        public const long ContextRefreshMs = 200;

        // ---- v0.9: UI Automation context snapshot (timer writes, hook reads) ----
        private ContextInfo _contextSnapshot;
        private IntPtr _contextHwnd = IntPtr.Zero;
        private bool _contextValid;
        private long _contextUpdatedMs;
        private IntPtr _uiaBlockedHwnd = IntPtr.Zero;
        private string _uiaBlockedReason;
        /// <summary>Number of (window, reason) context-block transitions logged.</summary>
        public long ContextBlocks;

        public ForegroundMonitor(AppConfig config, GameDetector game, IContextProbe contextProbe)
        {
            if (config == null) throw new ArgumentNullException("config");
            _config = config;
            _game = game != null ? game : new GameDetector(config, new Win32WindowProbe());
            _contextProbe = contextProbe != null ? contextProbe : UiaContext.CreateDefaultProbe(_config);
        }

        public GameDetector Games { get { return _game; } }
        public IContextProbe Probe { get { return _contextProbe; } }
        /// <summary>Last published UIA snapshot; the hook reads this reference in O(1).</summary>
        internal ContextInfo Snapshot { get { return _contextSnapshot; } }

        // ------------------------------------------------------------------
        //  game detection
        // ------------------------------------------------------------------
        public bool IsGameForeground(IntPtr hwnd, string processOverride, out string proc, out string reason)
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

        internal void ResetContextSnapshot()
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
        public bool IsContextBlocked(IntPtr hwnd, string where)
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

        // ------------------------------------------------------------------
        //  process-name cache for foreground windows
        // ------------------------------------------------------------------
        public string ProcessNameForWindow(IntPtr hwnd)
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

        public void ClearProcessCache()
        {
            _processNames.Clear();
        }

        /// <summary>Release the UIA probe (its MTA worker thread) with the monitor.</summary>
        public void Dispose()
        {
            IDisposable probe = _contextProbe as IDisposable;
            if (probe != null)
            {
                try { probe.Dispose(); } catch (Exception ex) { Logger.Error("probe-dispose", ex); }
            }
        }
    }
}
