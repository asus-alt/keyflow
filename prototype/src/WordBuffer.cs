// WordBuffer.cs -- accumulates the characters of the word currently being typed.
using System.Collections.Generic;
using System.Text;

namespace KeyFlow
{
    public sealed class WordBuffer
    {
        public const int MaxLength = 44;
        private readonly StringBuilder _sb = new StringBuilder();
        // v0.15.4: parallel per-character Shift/CapsLock modifier bits
        // (LayoutMap.Mod).  Needed for keys that are punctuation in the current
        // layout but letters in the other one: their case is not visible in the text.
        private readonly List<byte> _mods = new List<byte>();
        private bool _dropped;
        private string _startLayout;

        public string Text { get { return _sb.ToString(); } }
        public int Length { get { return _sb.Length; } }
        /// <summary>Clock value when the first character of this word was appended (0 = empty).</summary>
        public long StartedMs { get; set; }
        public bool IsEmpty { get { return _sb.Length == 0; } }
        public string StartLayout { get { return _startLayout; } }
        /// <summary>True when the word grew past MaxLength and was discarded.</summary>
        public bool Dropped { get { return _dropped; } }
        public bool CanConvert { get { return _sb.Length > 0 && !_dropped; } }
        /// <summary>v0.15.4: copy of the per-character modifier bits aligned with Text.</summary>
        public byte[] Mods { get { return _mods.ToArray(); } }

        public void Append(char ch, string layout)
        {
            Append(ch, layout, char.IsUpper(ch), false);
        }

        public void Append(char ch, string layout, bool shift, bool caps)
        {
            if (_sb.Length == 0) _startLayout = layout;
            if (_sb.Length >= MaxLength)
            {
                _dropped = true;
                _sb.Length = 0;
                _mods.Clear();
                return;
            }
            _sb.Append(ch);
            _mods.Add(LayoutMap.Mod(shift, caps));
        }

        /// <summary>Replace the buffer with already converted text (used after a layout toggle).</summary>
        public void SetText(string text, string layout)
        {
            SetText(text, layout, null);
        }

        /// <summary>v0.15.4: replace the buffer and keep the key modifier bits of the
        /// converted text (null derives Shift from the letters' own case).</summary>
        public void SetText(string text, string layout, byte[] mods)
        {
            _sb.Length = 0;
            _mods.Clear();
            _dropped = false;
            _startLayout = layout;
            StartedMs = 0;
            if (string.IsNullOrEmpty(text))
            {
                _startLayout = null;
                return;
            }
            if (text.Length > MaxLength)
            {
                _dropped = true;
                _startLayout = null;
                return;
            }
            _sb.Append(text);
            for (int i = 0; i < text.Length; i++)
                _mods.Add(mods != null && i < mods.Length ? mods[i]
                                       : LayoutMap.Mod(char.IsUpper(text[i]), false));
        }

        public bool Backspace()
        {
            if (_sb.Length == 0) return false;
            _sb.Length = _sb.Length - 1;
            if (_mods.Count > 0) _mods.RemoveAt(_mods.Count - 1);
            if (_sb.Length == 0) { _startLayout = null; StartedMs = 0; }
            return true;
        }

        public void Reset()
        {
            _sb.Length = 0;
            _mods.Clear();
            _startLayout = null;
            _dropped = false;
            StartedMs = 0;
        }
    }
}
