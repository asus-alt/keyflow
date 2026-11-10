// ClipboardHelper.cs -- clipboard save/restore for the "convert selection" hotkey.
using System.Windows.Forms;

namespace KeyFlow
{
    public static class ClipboardHelper
    {
        public static string TryGetText()
        {
            try
            {
                if (Clipboard.ContainsText()) return Clipboard.GetText();
                return null;
            }
            catch { return null; }
        }

        public static bool TrySetText(string text)
        {
            try
            {
                if (text == null) Clipboard.Clear();
                else Clipboard.SetText(text);
                return true;
            }
            catch { return false; }
        }

        public static uint Sequence()
        {
            return Native.GetClipboardSequenceNumber();
        }
    }
}
