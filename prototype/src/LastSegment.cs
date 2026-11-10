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
        public string Separator;   // " ", "\r", "\t" or "" (punctuation already part of Text)
        public long TimestampMs;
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
            set { lock (_sync) _enabled = value; }
        }

        public long TimeoutMs
        {
            get { lock (_sync) return _timeoutMs; }
            set { lock (_sync) { if (value < 1000) value = 1000; _timeoutMs = value; } }
        }

        public LastSegmentRecord Last { get { lock (_sync) return _last; } }

        public void Record(IntPtr hwnd, string text, string layout, string separator, long nowMs)
        {
            if (!_enabled || hwnd == IntPtr.Zero || string.IsNullOrEmpty(text)) return;
            LastSegmentRecord r = new LastSegmentRecord();
            r.Hwnd = hwnd;
            r.Text = text;
            r.Layout = layout;
            r.Separator = separator == null ? "" : separator;
            r.TimestampMs = nowMs;
            lock (_sync) { _last = r; }
        }

        /// <summary>Replace the remembered text/layout after a toggle, keeping window/separator.</summary>
        public void UpdateConverted(string text, string layout, long nowMs)
        {
            lock (_sync)
            {
                if (_last == null) return;
                _last.Text = text;
                _last.Layout = layout;
                _last.TimestampMs = nowMs;
            }
        }

        public void Invalidate()
        {
            lock (_sync) { _last = null; }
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
