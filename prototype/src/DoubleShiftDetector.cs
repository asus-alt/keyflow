// DoubleShiftDetector.cs -- recognises the "double tap Left Shift" gesture.
//
// Rules (see README "Double Left Shift"): two VK_LSHIFT key-down events with exactly one key-up
// between them, a gap shorter than the configured window, no other key in between
// and no other modifier held.  Auto-repeat of a held Shift is ignored, and a triple
// tap triggers at most once (after firing the state machine starts over).
namespace KeyFlow
{
    public sealed class DoubleShiftDetector
    {
        private readonly object _sync = new object();
        private int _windowMs = 400;
        private long _firstDownMs;
        private bool _awaitingSecond;
        private bool _lshiftDown;
        private int _triggerCount;

        public DoubleShiftDetector(int windowMs)
        {
            if (windowMs < 1) windowMs = 400;
            _windowMs = windowMs;
        }

        public int WindowMs
        {
            get { lock (_sync) return _windowMs; }
            set { lock (_sync) { if (value < 1) value = 400; _windowMs = value; } }
        }

        public int TriggerCount { get { lock (_sync) return _triggerCount; } }

        public void Reset()
        {
            lock (_sync)
            {
                _awaitingSecond = false;
                _lshiftDown = false;
                _firstDownMs = 0;
            }
        }

        /// <summary>Feed a key-down event. Returns true when the double-Shift gesture completes.</summary>
        public bool OnKeyDown(int vk, long nowMs, bool otherModifierHeld)
        {
            lock (_sync)
            {
                if (vk == Native.VK_LSHIFT)
                {
                    if (_lshiftDown) return false; // auto-repeat of a held key
                    _lshiftDown = true;
                    if (otherModifierHeld)
                    {
                        _awaitingSecond = false;
                        return false;
                    }
                    if (_awaitingSecond)
                    {
                        _awaitingSecond = false;
                        long delta = nowMs - _firstDownMs;
                        if (delta >= 0 && delta < _windowMs)
                        {
                            _triggerCount++;
                            return true;
                        }
                        // Too slow: this press becomes the first press of a new attempt.
                        _awaitingSecond = true;
                        _firstDownMs = nowMs;
                        return false;
                    }
                    _awaitingSecond = true;
                    _firstDownMs = nowMs;
                    return false;
                }

                // Any other key (letters, F-keys, other modifiers) breaks the pending pair.
                _awaitingSecond = false;
                return false;
            }
        }

        /// <summary>Feed a key-up event. Only Left Shift affects the state machine.</summary>
        public void OnKeyUp(int vk)
        {
            lock (_sync)
            {
                if (vk == Native.VK_LSHIFT) _lshiftDown = false;
            }
        }
    }
}
