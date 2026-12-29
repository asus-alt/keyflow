// LastSegment.cs -- remembers the last completed text segment (word + separator) so the
// double Left Shift gesture can toggle its keyboard layout at any later moment.
//
// v0.3 semantics: this is NOT an undo record. The segment stays valid while the user
// keeps typing; it is only invalidated when the caret/context moves (mouse click,
// navigation keys, Backspace, Esc, Ctrl/Alt/Win shortcuts, focus change) or when
// segmentConvertTimeoutMs expires. Toggling the segment updates it, so pressing the
// gesture again toggles the exact same text back.
using System;

namespace KeyFlow
{
    public sealed class LastSegmentRecord
    {
        public IntPtr Hwnd;
        public string Text;        // word text in the layout it was typed in
        public string Layout;      // layout of Text ("en"/"ru"/"uk")
        // Literal text between the token and the caret: spaces appended after the word
        // (possibly several) or a punctuation character in an edge case where it was typed
        // in a different layout than Text.  It is never layout-converted.
        public string Separator;
        public long TimestampMs;
        // Leading punctuation typed right before the word (a quote, a bracket) plus the
        // layout it was typed in: the gesture converts it together with the word, but it
        // may belong to a different layout than the word (e.g. a quote typed in EN and a
        // word auto-converted to RU).
        public string LeadText;
        public string LeadLayout;
        // ---- v0.8: learning from corrections ----
        /// <summary>True when the text in the document was auto-corrected (not typed).</summary>
        public bool AutoConverted;
        /// <summary>What the user had typed before the auto-correction (detector input).</summary>
        public string SourceText;
        /// <summary>Layout of <see cref="SourceText"/> (the layout the user typed in).</summary>
        public string SourceLayout;
        // ---- v0.15.4: key modifier bits aligned with Text / LeadText ----
        /// <summary>Per-character Shift/CapsLock bits (LayoutMap.Mod) of Text.</summary>
        public byte[] Mods;
        /// <summary>Per-character Shift/CapsLock bits (LayoutMap.Mod) of LeadText.</summary>
        public byte[] LeadMods;
    }

    public sealed class LastSegmentManager
    {
        private readonly object _sync = new object();
        private LastSegmentRecord _last;
        private bool _enabled = true;
        private long _timeoutMs = 60000;

        public bool Enabled
        {
            get { lock (_sync) return _enabled; }
            set
            {
                lock (_sync)
                {
                    _enabled = value;
                    // Switching the feature off discards the snapshot: if it is enabled
                    // again later (same process), the old document tail is not trustworthy.
                    if (!value) _last = null;
                }
            }
        }

        public long TimeoutMs
        {
            get { lock (_sync) return _timeoutMs; }
            set { lock (_sync) { if (value < 1000) value = 1000; _timeoutMs = value; } }
        }

        public LastSegmentRecord Last { get { lock (_sync) return _last; } }

        /// <summary>How many trailing separator characters may be accumulated before the
        /// record is dropped.  A long run of spaces can no longer be tied reliably to the
        /// segment, so the gesture fails closed instead of guessing how many Backspaces to send.</summary>
        public const int MaxSeparatorLength = 4;

        public void Record(IntPtr hwnd, string text, string layout, string separator, long nowMs)
        {
            Record(hwnd, text, layout, separator, nowMs, null, null, null, null);
        }

        public void Record(IntPtr hwnd, string text, string layout, string separator, long nowMs,
                           string leadText, string leadLayout)
        {
            Record(hwnd, text, layout, separator, nowMs, leadText, leadLayout, false, null, null, null, null);
        }

        /// <summary>v0.15.4: record text together with its key modifier bits.</summary>
        public void Record(IntPtr hwnd, string text, string layout, string separator, long nowMs,
                           string leadText, string leadLayout, byte[] mods, byte[] leadMods)
        {
            Record(hwnd, text, layout, separator, nowMs, leadText, leadLayout, false, null, null, mods, leadMods);
        }

        /// <summary>v0.8: also remember whether the text was auto-corrected and what the user
        /// had typed before it (used to learn words the user immediately undoes).</summary>
        public void Record(IntPtr hwnd, string text, string layout, string separator, long nowMs,
                           string leadText, string leadLayout,
                           bool autoConverted, string sourceText, string sourceLayout)
        {
            Record(hwnd, text, layout, separator, nowMs, leadText, leadLayout,
                   autoConverted, sourceText, sourceLayout, null, null);
        }

        /// <summary>v0.15.4: full record, including per-character key modifier bits for Text
        /// and LeadText (see LayoutMap.Convert).</summary>
        public void Record(IntPtr hwnd, string text, string layout, string separator, long nowMs,
                           string leadText, string leadLayout,
                           bool autoConverted, string sourceText, string sourceLayout,
                           byte[] mods, byte[] leadMods)
        {
            if (!_enabled || hwnd == IntPtr.Zero || string.IsNullOrEmpty(text)) return;
            LastSegmentRecord r = new LastSegmentRecord();
            r.Hwnd = hwnd;
            r.Text = text;
            r.Layout = layout;
            r.Separator = separator == null ? "" : separator;
            r.TimestampMs = nowMs;
            r.LeadText = leadText == null ? "" : leadText;
            r.LeadLayout = leadLayout;
            r.AutoConverted = autoConverted;
            r.SourceText = sourceText;
            r.SourceLayout = sourceLayout;
            r.Mods = mods;
            r.LeadMods = leadMods;
            lock (_sync) { _last = r; }
        }

        /// <summary>Replace the remembered text/layout after a toggle, keeping window/separator.</summary>
        public void UpdateConverted(string text, string layout, long nowMs)
        {
            UpdateConverted(text, layout, null, null, nowMs, null, null);
        }

        /// <summary>Replace text, layout and leading punctuation after a toggle.</summary>
        public void UpdateConverted(string text, string layout, string leadText, string leadLayout, long nowMs)
        {
            UpdateConverted(text, layout, leadText, leadLayout, nowMs, null, null);
        }

        /// <summary>v0.15.4: update converted text and its key modifier bits.</summary>
        public void UpdateConverted(string text, string layout, string leadText, string leadLayout, long nowMs,
                                    byte[] mods, byte[] leadMods)
        {
            lock (_sync)
            {
                if (_last == null) return;
                _last.Text = text;
                _last.Layout = layout;
                _last.LeadText = leadText == null ? "" : leadText;
                _last.LeadLayout = leadLayout;
                _last.Mods = mods;
                _last.LeadMods = leadMods;
                _last.TimestampMs = nowMs;
                // the segment no longer represents an auto-correction, so a repeated
                // gesture must not learn the same word again
                _last.AutoConverted = false;
            }
        }

        public void Invalidate()
        {
            lock (_sync) { _last = null; }
        }

        /// <summary>Extend the CURRENT segment with literal text typed at its right edge
        /// (the pipeline calls this for a Space pressed while the word buffer is empty).
        /// The old guard only remembered the first terminator; further spaces were left in
        /// the document but not in Separator, so the toggle erased one character too few.
        /// Returns true when the tail was extended.  A stale/foreign segment is not touched;
        /// an over-long tail invalidates the record.</summary>
        public bool AppendSeparator(IntPtr hwnd, string separator, long nowMs)
        {
            if (hwnd == IntPtr.Zero || string.IsNullOrEmpty(separator)) return false;
            lock (_sync)
            {
                if (!_enabled || _last == null || _last.Hwnd != hwnd) return false;
                long age = nowMs - _last.TimestampMs;
                if (age < 0 || age > _timeoutMs)
                {
                    _last = null;
                    return false;
                }
                string current = _last.Separator ?? "";
                if (current.Length + separator.Length > MaxSeparatorLength)
                {
                    _last = null;
                    return false;
                }
                _last.Separator = current + separator;
                _last.TimestampMs = nowMs;
                return true;
            }
        }

        /// <summary>Return the segment when it belongs to <paramref name="hwnd"/> and is still fresh.</summary>
        public LastSegmentRecord Peek(IntPtr hwnd, long nowMs)
        {
            string ignored;
            return PeekEx(hwnd, nowMs, out ignored);
        }

        /// <summary>Like Peek, but also explains WHY there is no usable segment.</summary>
        public LastSegmentRecord PeekEx(IntPtr hwnd, long nowMs, out string reason)
        {
            lock (_sync)
            {
                reason = null;
                if (!_enabled)
                {
                    reason = "segment tracking is disabled";
                    return null;
                }
                if (_last == null)
                {
                    reason = "no segment recorded yet";
                    return null;
                }
                if (_last.Hwnd != hwnd)
                {
                    reason = "segment belongs to another window (hwnd=" + _last.Hwnd.ToInt64().ToString("X")
                             + ", current hwnd=" + hwnd.ToInt64().ToString("X") + ")";
                    return null;
                }
                long age = nowMs - _last.TimestampMs;
                if (age < 0 || age > _timeoutMs)
                {
                    reason = "segment expired (age=" + age + "ms, timeout=" + _timeoutMs + "ms)";
                    _last = null;
                    return null;
                }
                return _last;
            }
        }
    }
}
