// KeyboardHook.cs -- thin abstraction over WH_KEYBOARD_LL installation.
//
// The pipeline talks to IKeyboardHook instead of calling SetWindowsHookEx directly,
// so --selftest can verify the "suspend the hook while a game is in focus" and
// "manual pause" logic with counters and WITHOUT installing a real global hook.
using System;

namespace KeyFlow
{
    public interface IKeyboardHook
    {
        bool Install();
        void Uninstall();
        bool Installed { get; }
        /// <summary>Native hook handle (IntPtr.Zero for test doubles); only used for CallNextHookEx.</summary>
        IntPtr Handle { get; }
    }

    public sealed class Win32KeyboardHook : IKeyboardHook
    {
        private readonly Native.LowLevelKeyboardProc _proc;
        private IntPtr _handle = IntPtr.Zero;

        internal Win32KeyboardHook(Native.LowLevelKeyboardProc proc)
        {
            if (proc == null) throw new ArgumentNullException("proc");
            _proc = proc;
        }

        public bool Install()
        {
            if (_handle != IntPtr.Zero) return true;
            _handle = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _proc, Native.GetModuleHandle(null), 0);
            return _handle != IntPtr.Zero;
        }

        public void Uninstall()
        {
            if (_handle == IntPtr.Zero) return;
            Native.UnhookWindowsHookEx(_handle);
            _handle = IntPtr.Zero;
        }

        public bool Installed { get { return _handle != IntPtr.Zero; } }
        public IntPtr Handle { get { return _handle; } }
    }
}
