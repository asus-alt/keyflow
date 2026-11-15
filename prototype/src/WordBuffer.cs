// WordBuffer.cs -- accumulates the characters of the word currently being typed.
using System.Text;

namespace KeyFlow
{
    public sealed class WordBuffer
    {
        public const int MaxLength = 44;
        private readonly StringBuilder _sb = new StringBuilder();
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

        public void Append(char ch, string layout)
        {
            if (_sb.Length == 0) _startLayout = layout;
            if (_sb.Length >= MaxLength)
            {
                _dropped = true;
                _sb.Length = 0;
                return;
            }
            _sb.Append(ch);
        }

        /// <summary>Replace the buffer with already converted text (used after a layout toggle).</summary>
        public void SetText(string text, string layout)
        {
            _sb.Length = 0;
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
        }

        public bool Backspace()
        {
            if (_sb.Length == 0) return false;
            _sb.Length = _sb.Length - 1;
            if (_sb.Length == 0) { _startLayout = null; StartedMs = 0; }
            return true;
        }

        public void Reset()
        {
            _sb.Length = 0;
            _startLayout = null;
            _dropped = false;
            StartedMs = 0;
        }
    }
}
