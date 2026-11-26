// HotkeyWindow.cs -- hidden message window for RegisterHotKey; parses hotkey specs.
using System;
using System.Collections.Generic;
using System.Windows.Forms;

namespace KeyFlow
{
    public sealed class HotkeyWindow : NativeWindow, IDisposable
    {
        public const int IdLastWord = 1;
        public const int IdSelection = 2;
        /// <summary>v0.11: add the selection (or the last word) to userWords.</summary>
        public const int IdAddWord = 3;
        /// <summary>v0.12: cycle the case of the selected text.</summary>
        public const int IdCycleCase = 4;
        private const uint MOD_NOREPEAT = 0x4000;

        private readonly List<int> _registered = new List<int>();
        private bool _disposed;

        public event Action<int> HotkeyPressed;
        public event Action QuitRequested;

        public HotkeyWindow()
        {
            CreateParams cp = new CreateParams();
            cp.Caption = "KeyFlowHotkeyWindow";
            CreateHandle(cp);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_CLOSE)
            {
                Action quit = QuitRequested;
                if (quit != null) quit();
                return;
            }
            if (m.Msg == Native.WM_HOTKEY)
            {
                Action<int> handler = HotkeyPressed;
                if (handler != null)
                {
                    try { handler(m.WParam.ToInt32()); }
                    catch (Exception ex) { Logger.Error("hotkey-handler", ex); }
                }
                return;
            }
            base.WndProc(ref m);
        }

        public void RegisterHotkeys(AppConfig config)
        {
            UnregisterAll();
            if (config == null || !config.HotkeysEnabled) return;
            List<string> registeredSpecs = new List<string>();
            TryRegister(IdLastWord, config.HotkeyLastWord, registeredSpecs);
            TryRegister(IdSelection, config.HotkeySelection, registeredSpecs);
            // v0.11: the add-word hotkey. Registering the same combination twice always
            // fails (Win32 error 1409), so a spec shared by two actions is registered once.
            TryRegister(IdAddWord, config.HotkeyAddWord, registeredSpecs);
            // v0.12: cycle the case of the selection.
            TryRegister(IdCycleCase, config.HotkeyCycleCase, registeredSpecs);
        }

        private void TryRegister(int id, string spec, List<string> registeredSpecs)
        {
            if (string.IsNullOrEmpty(spec)) return;
            for (int i = 0; i < registeredSpecs.Count; i++)
            {
                if (string.Equals(registeredSpecs[i], spec, StringComparison.OrdinalIgnoreCase))
                {
                    Logger.Write("hotkey '" + spec + "' is used by more than one action; registered once");
                    return;
                }
            }
            uint mods, vk;
            if (!ParseHotkey(spec, out mods, out vk))
            {
                Logger.Write("WARN cannot parse hotkey '" + spec + "'");
                return;
            }
            if (Native.RegisterHotKey(Handle, id, mods | MOD_NOREPEAT, vk))
            {
                _registered.Add(id);
                registeredSpecs.Add(spec);
            }
            else Logger.Write("WARN RegisterHotKey(" + spec + ") failed, error=" + Native.LastError());
        }

        public void UnregisterAll()
        {
            for (int i = 0; i < _registered.Count; i++) Native.UnregisterHotKey(Handle, _registered[i]);
            _registered.Clear();
        }

        public static bool ParseHotkey(string spec, out uint modifiers, out uint vk)
        {
            modifiers = 0;
            vk = 0;
            if (string.IsNullOrEmpty(spec)) return false;
            string[] parts = spec.Split(new char[] { '+' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return false;
            for (int i = 0; i < parts.Length; i++) parts[i] = parts[i].Trim();
            for (int i = 0; i < parts.Length; i++)
            {
                string p = parts[i];
                string lower = p.ToLowerInvariant();
                bool last = i == parts.Length - 1;
                if (lower == "ctrl" || lower == "control") { if (last) return false; modifiers |= Native.MOD_CONTROL; }
                else if (lower == "shift") { if (last) return false; modifiers |= Native.MOD_SHIFT; }
                else if (lower == "alt") { if (last) return false; modifiers |= Native.MOD_ALT; }
                else if (lower == "win") { if (last) return false; modifiers |= Native.MOD_WIN; }
                else if (last)
                {
                    if (!TryParseKey(p, out vk)) return false;
                }
                else return false;
            }
            return vk != 0;
        }

        private static bool TryParseKey(string token, out uint vk)
        {
            vk = 0;
            if (token.Length == 1)
            {
                char c = char.ToUpperInvariant(token[0]);
                if (c >= 'A' && c <= 'Z') { vk = (uint)c; return true; }
                if (c >= '0' && c <= '9') { vk = (uint)c; return true; }
                return false;
            }
            string upper = token.ToUpperInvariant();
            if (upper.Length >= 2 && upper[0] == 'F')
            {
                int n;
                if (int.TryParse(upper.Substring(1), out n) && n >= 1 && n <= 24)
                {
                    vk = (uint)(0x70 + n - 1);
                    return true;
                }
                return false;
            }
            if (upper == "SPACE") { vk = Native.VK_SPACE; return true; }
            if (upper == "TAB") { vk = Native.VK_TAB; return true; }
            if (upper == "ENTER" || upper == "RETURN") { vk = Native.VK_RETURN; return true; }
            if (upper == "ESC" || upper == "ESCAPE") { vk = Native.VK_ESCAPE; return true; }
            if (upper == "BACKSPACE") { vk = Native.VK_BACK; return true; }
            if (upper == "INSERT") { vk = Native.VK_INSERT; return true; }
            if (upper == "DELETE") { vk = Native.VK_DELETE; return true; }
            if (upper == "HOME") { vk = Native.VK_HOME; return true; }
            if (upper == "END") { vk = Native.VK_END; return true; }
            if (upper == "PAGEUP" || upper == "PGUP") { vk = Native.VK_PRIOR; return true; }
            if (upper == "PAGEDOWN" || upper == "PGDN") { vk = Native.VK_NEXT; return true; }
            if (upper == "PAUSE") { vk = 0x13; return true; }
            return false;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            UnregisterAll();
            if (Handle != IntPtr.Zero) DestroyHandle();
        }
    }
}
