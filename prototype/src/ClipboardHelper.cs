// ClipboardHelper.cs -- clipboard capture/restore for the selection hotkeys (v0.15).
//
// v0.14 and older saved only TEXT (Clipboard.GetText) and restored it with
// Clipboard.SetText(saved).  When the clipboard held an image or copied files,
// GetText returned null and the "restore" cleared the clipboard instead.
// v0.15 snapshots the whole data object (all formats) and restores it as-is;
// a null text never means "clear the clipboard" any more.
using System.Windows.Forms;

namespace KeyFlow
{
    /// <summary>A copy of everything the clipboard held at capture time.</summary>
    public sealed class ClipboardBackup
    {
        /// <summary>Owned IDataObject with all formats, or null when the clipboard was empty.</summary>
        public IDataObject Data;
        /// <summary>True when the clipboard was readable and contained no data at all.</summary>
        public bool WasEmpty;
    }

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

        /// <summary>Put plain text on the clipboard. A null/empty text is a no-op: it must
        /// never clear whatever the user has in the clipboard (v0.15).</summary>
        public static bool TrySetText(string text)
        {
            try
            {
                if (string.IsNullOrEmpty(text)) return false;
                Clipboard.SetText(text);
                return true;
            }
            catch { return false; }
        }

        /// <summary>Snapshot every format on the clipboard (text, image, file list, HTML...).
        /// Returns null when the clipboard cannot be read at all: callers must then leave it
        /// alone (Restore(null) does nothing).</summary>
        public static ClipboardBackup Capture()
        {
            try
            {
                ClipboardBackup backup = new ClipboardBackup();
                IDataObject source = Clipboard.GetDataObject();
                DataObject copy = new DataObject();
                bool any = false;
                if (source != null)
                {
                    string[] formats = source.GetFormats(false);
                    for (int i = 0; i < formats.Length; i++)
                    {
                        try
                        {
                            object value = source.GetData(formats[i], false);
                            if (value == null) continue;
                            copy.SetData(formats[i], false, value);
                            any = true;
                        }
                        catch { }
                    }
                }
                backup.Data = any ? copy : null;
                backup.WasEmpty = !any;
                return backup;
            }
            catch { return null; }
        }

        /// <summary>Put a captured snapshot back. Null backup = capture failed -> do nothing.
        /// A snapshot that was empty restores an empty clipboard.</summary>
        public static bool Restore(ClipboardBackup backup)
        {
            if (backup == null) return false;
            try
            {
                if (backup.WasEmpty || backup.Data == null) Clipboard.Clear();
                else Clipboard.SetDataObject(backup.Data, true);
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
