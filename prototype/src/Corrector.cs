// Corrector.cs -- the only place in KeyFlow that synthesizes keyboard input.
// Everything here must be called ONLY in active mode and only as a response to
// a confident decision or an explicit user hotkey.
using System;
using System.Threading;

namespace KeyFlow
{
    /// <summary>Abstraction over the input-synthesis backend so the pipeline can be
    /// exercised in tests with zero real input (see --selftest).</summary>
    public interface ITextCorrector
    {
        void Retype(int backspaces, string text, string targetLayout);
        string ConvertSelection(string sourceLayout, out string error);
        void SwitchLayout(string layout);
        /// <summary>v0.12: replace the last <paramref name="backspaces"/> characters with a
        /// substitution template; <paramref name="cursorBack"/> Left arrows are sent afterwards
        /// (cursor marker support).  The keyboard layout is not touched.</summary>
        void Substitute(int backspaces, string text, int cursorBack);
    }

    public sealed class Win32Corrector : ITextCorrector
    {
        public void Retype(int backspaces, string text, string targetLayout)
        {
            Corrector.Retype(backspaces, text, targetLayout);
        }

        public string ConvertSelection(string sourceLayout, out string error)
        {
            return Corrector.ConvertSelection(sourceLayout, out error);
        }

        public void SwitchLayout(string layout)
        {
            Corrector.SwitchActiveLayout(layout);
        }

        public void Substitute(int backspaces, string text, int cursorBack)
        {
            Corrector.Substitute(backspaces, text, cursorBack);
        }
    }

    public static class Corrector
    {
        /// <summary>v0.15: the whole string goes out as ONE SendInput batch (2 events per
        /// character) instead of two system calls per character inside the hook.</summary>
        public static void SendUnicodeText(string text)
        {
            Native.SendUnicodeText(text);
        }

        /// <summary>v0.15: all Backspaces in one SendInput batch.</summary>
        public static void SendBackspaces(int count)
        {
            if (count > 0) Native.SendInputs(Native.BuildVirtualKeyInputs(count, (ushort)Native.VK_BACK));
        }

        /// <summary>v0.12: send Ctrl+C (the copy chord used by the selection helpers).</summary>
        public static void SendCopyChord()
        {
            SendCtrlKey(0x43); // 'C'
        }

        /// <summary>v0.12: send Ctrl+V (the paste chord used by the selection helpers).</summary>
        public static void SendPasteChord()
        {
            SendCtrlKey(0x56); // 'V'
        }

        /// <summary>v0.12: send <paramref name="count"/> Left arrows (substitution cursor marker).</summary>
        public static void SendArrowLeft(int count)
        {
            if (count > 0) Native.SendInputs(Native.BuildVirtualKeyInputs(count, (ushort)Native.VK_LEFT));
        }

        /// <summary>v0.12: replace the last <paramref name="backspaces"/> characters with a
        /// substitution template and move the caret back by <paramref name="cursorBack"/>.
        /// The keyboard layout is intentionally NOT switched: a template is layout-agnostic.</summary>
        public static void Substitute(int backspaces, string text, int cursorBack)
        {
            if (backspaces < 0) backspaces = 0;
            if (cursorBack < 0) cursorBack = 0;
            // v0.15: Backspaces + template + Left arrows are packed into ONE SendInput
            // batch, so the keystrokes cannot interleave with the user's next key.
            Native.INPUT[] backs = Native.BuildVirtualKeyInputs(backspaces, (ushort)Native.VK_BACK);
            Native.INPUT[] chars = Native.BuildUnicodeInputs(text);
            Native.INPUT[] arrows = Native.BuildVirtualKeyInputs(cursorBack, (ushort)Native.VK_LEFT);
            Native.INPUT[] all = new Native.INPUT[backs.Length + chars.Length + arrows.Length];
            Array.Copy(backs, 0, all, 0, backs.Length);
            Array.Copy(chars, 0, all, backs.Length, chars.Length);
            Array.Copy(arrows, 0, all, backs.Length + chars.Length, arrows.Length);
            Native.SendInputs(all);
        }

        public static bool SwitchActiveLayout(string layout)
        {
            if (string.IsNullOrEmpty(layout) || layout == LayoutMap.Unknown) return false;
            if (LayoutMap.ActiveLayout() == layout) return true;
            bool ok = LayoutMap.SwitchActiveLayout(layout);
            Thread.Sleep(15);
            return ok;
        }

        /// <summary>Replace the last <paramref name="backspaces"/> characters with <paramref name="text"/> and switch layout.</summary>
        public static bool Retype(int backspaces, string text, string targetLayout)
        {
            if (backspaces < 0) backspaces = 0;
            SendBackspaces(backspaces);
            if (!string.IsNullOrEmpty(targetLayout))
            {
                if (!SwitchActiveLayout(targetLayout))
                {
                    // text is sent as Unicode so it still lands correctly; only the
                    // *next* keystrokes would be in the old layout.
                    Logger.Write("WARN layout switch to '" + targetLayout + "' failed");
                }
            }
            SendUnicodeText(text);
            return true;
        }

        private static void SendCtrlKey(ushort vk)
        {
            Native.INPUT[] arr = new Native.INPUT[4];
            arr[0] = MakeKey((ushort)Native.VK_CONTROL, false);
            arr[1] = MakeKey(vk, false);
            arr[2] = MakeKey(vk, true);
            arr[3] = MakeKey((ushort)Native.VK_CONTROL, true);
            Native.SendInput(4, arr, System.Runtime.InteropServices.Marshal.SizeOf(typeof(Native.INPUT)));
        }

        private static Native.INPUT MakeKey(ushort vk, bool keyUp)
        {
            Native.INPUT inp = new Native.INPUT();
            inp.type = Native.INPUT_KEYBOARD;
            inp.u.ki.wVk = vk;
            inp.u.ki.wScan = 0;
            inp.u.ki.dwFlags = keyUp ? Native.KEYEVENTF_KEYUP : 0;
            inp.u.ki.time = 0;
            inp.u.ki.dwExtraInfo = IntPtr.Zero;
            return inp;
        }

        /// <summary>
        /// Convert the current selection: Ctrl+C -> read clipboard -> convert -> Ctrl+V -> restore
        /// the previous clipboard text. Returns the converted text or null. Active mode only.
        /// </summary>
        public static string ConvertSelection(string sourceLayout, out string error)
        {
            error = null;
            ClipboardBackup saved = ClipboardHelper.Capture();   // v0.15: every format, not only text
            uint seq = ClipboardHelper.Sequence();
            SendCtrlKey(0x43); // 'C'

            uint changedSeq = seq;
            string selection = null;
            for (int i = 0; i < 35; i++)
            {
                Thread.Sleep(20);
                changedSeq = ClipboardHelper.Sequence();
                if (changedSeq != seq)
                {
                    selection = ClipboardHelper.TryGetText();
                    if (!string.IsNullOrEmpty(selection)) break;
                }
            }
            if (changedSeq == seq || string.IsNullOrEmpty(selection))
            {
                ClipboardHelper.Restore(saved);
                error = "no text selection copied from the focused application";
                return null;
            }

            string target = LayoutMap.Other(sourceLayout);
            string converted = LayoutMap.Convert(selection, sourceLayout, target);
            if (!ClipboardHelper.TrySetText(converted))
            {
                ClipboardHelper.Restore(saved);
                error = "could not write the converted text to the clipboard";
                return null;
            }
            SendCtrlKey(0x56); // 'V'
            Thread.Sleep(120);
            ClipboardHelper.Restore(saved);
            Logger.Write("convert-selection: layout=" + sourceLayout + " chars=" + selection.Length
                         + " -> " + converted.Length);
            return converted;
        }

        /// <summary>v0.11: copy the current selection (Ctrl+C) and return its text.  The
        /// clipboard is restored to whatever it held before, so the "add word to dictionary"
        /// hotkey does not destroy the user's clipboard.  Synthesizes input, therefore only
        /// called from the tray/hotkey path in active mode (never from --selftest).</summary>
        public static string CopySelectionText(out string error)
        {
            error = null;
            ClipboardBackup saved = ClipboardHelper.Capture();   // v0.15: restore every format, not only text
            uint seq = ClipboardHelper.Sequence();
            SendCtrlKey(0x43); // Ctrl+C

            uint changedSeq = seq;
            string selection = null;
            for (int i = 0; i < 35; i++)
            {
                Thread.Sleep(20);
                changedSeq = ClipboardHelper.Sequence();
                if (changedSeq != seq)
                {
                    selection = ClipboardHelper.TryGetText();
                    if (!string.IsNullOrEmpty(selection)) break;
                }
            }
            // put the user's previous clipboard content back (text, image, files...)
            ClipboardHelper.Restore(saved);
            if (changedSeq == seq || string.IsNullOrEmpty(selection))
            {
                error = "no text selection copied from the focused application";
                return null;
            }
            Logger.Write("add-word: copied a selection (" + selection.Length + " chars)");
            return selection;
        }
    }
}