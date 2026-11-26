// SelectionAccessor.cs -- read and replace the focused application's text selection (v0.12).
//
// The "cycle case of selection" hotkey must copy the selection (Ctrl+C), transform it and
// paste it back (Ctrl+V) while preserving the user's clipboard.  That flow lives in
// ClipboardSelectionAccessor; every low-level primitive (clipboard get/set, clipboard
// sequence number, the two chords, sleep) is injectable, so --selftest can exercise the
// complete save/restore logic with a fake clipboard and never touch the real one.
using System;
using System.Threading;

namespace KeyFlow
{
    /// <summary>Abstracts reading/replacing the current selection (see ClipboardSelectionAccessor).
    /// Tests inject a fake implementation so no real clipboard or input is involved.</summary>
    public interface ISelectionAccessor
    {
        /// <summary>Copy the current selection into the clipboard (Ctrl+C) and return its text;
        /// null when nothing was selected (the error explains why).</summary>
        string Read(out string error);

        /// <summary>Replace the current selection with <paramref name="text"/> (Ctrl+V) and
        /// restore the clipboard contents that were saved by <see cref="Read"/>.</summary>
        bool Write(string text, out string error);
    }

    /// <summary>Production accessor: Ctrl+C/Ctrl+V plus clipboard save/restore.  The test
    /// constructor takes injected primitives; the parameterless one uses the real Win32 /
    /// clipboard backend (Corrector + ClipboardHelper).  Only the tray/hotkey path uses the
    /// real one, and only in active mode.</summary>
    public sealed class ClipboardSelectionAccessor : ISelectionAccessor
    {
        /// <summary>How many 20 ms polls to wait for the clipboard sequence number to change.</summary>
        public const int CopyWaitIterations = 35;
        public const int CopyWaitStepMs = 20;
        /// <summary>Time given to the application to process Ctrl+V before the clipboard is restored.</summary>
        public const int PasteSettleMs = 120;

        private readonly Func<string> _getClipboard;
        private readonly Func<string, bool> _setClipboard;
        private readonly Func<uint> _sequence;
        private readonly Action _copyChord;
        private readonly Action _pasteChord;
        private readonly Action<int> _sleep;
        private string _savedClipboard;
        private bool _saved;

        public ClipboardSelectionAccessor()
            : this(new Func<string>(ClipboardHelper.TryGetText),
                   new Func<string, bool>(ClipboardHelper.TrySetText),
                   new Func<uint>(ClipboardHelper.Sequence),
                   new Action(Corrector.SendCopyChord),
                   new Action(Corrector.SendPasteChord),
                   new Action<int>(delegate(int ms) { Thread.Sleep(ms); }))
        {
        }

        /// <summary>Test/script friendly constructor: every side effect is injected.</summary>
        public ClipboardSelectionAccessor(Func<string> getClipboard, Func<string, bool> setClipboard,
                                          Func<uint> sequence, Action copyChord, Action pasteChord,
                                          Action<int> sleep)
        {
            _getClipboard = getClipboard ?? new Func<string>(delegate { return null; });
            _setClipboard = setClipboard ?? new Func<string, bool>(delegate(string text) { return false; });
            _sequence = sequence ?? new Func<uint>(delegate { return 0; });
            _copyChord = copyChord ?? new Action(delegate { });
            _pasteChord = pasteChord ?? new Action(delegate { });
            _sleep = sleep ?? new Action<int>(delegate(int ms) { });
        }

        /// <summary>Clipboard text saved by the last successful Read() (diagnostics/tests).</summary>
        internal string SavedClipboard { get { return _savedClipboard; } }

        public string Read(out string error)
        {
            error = null;
            _savedClipboard = _getClipboard();
            _saved = true;
            uint before = _sequence();
            _copyChord();
            uint changed = before;
            string selection = null;
            for (int i = 0; i < CopyWaitIterations; i++)
            {
                _sleep(CopyWaitStepMs);
                changed = _sequence();
                if (changed == before) continue;
                selection = _getClipboard();
                if (!string.IsNullOrEmpty(selection)) break;
            }
            // Restore the user's clipboard immediately: Write() will put the NEW text into
            // the clipboard itself, so the copied selection is only needed for the return
            // value. This way an aborted action (no letters, menu closed, ...) never leaves
            // the selection in the clipboard.
            if (_saved) _setClipboard(_savedClipboard);
            if (changed == before || string.IsNullOrEmpty(selection))
            {
                error = "no text selection copied from the focused application";
                return null;
            }
            return selection;
        }

        public bool Write(string text, out string error)
        {
            error = null;
            if (!_setClipboard(text))
            {
                error = "could not write the new text to the clipboard";
                return false;
            }
            _pasteChord();
            _sleep(PasteSettleMs);
            if (_saved)
            {
                // restore the user's clipboard (only the text form; images/HTML are lost,
                // exactly like the existing convert-selection hotkey)
                _setClipboard(_savedClipboard);
                _saved = false;
            }
            return true;
        }
    }
}
