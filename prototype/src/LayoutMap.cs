// LayoutMap.cs -- EN(QWERTY) <-> RU(YTsUKEN) <-> UK mapping and keyboard-layout utilities.
// ASCII-only source: all Cyrillic characters are written as \uXXXX escapes.
using System;
using System.Collections.Generic;
using System.Text;

namespace KeyFlow
{
    public static class LayoutMap
    {
        public const string En = "en";
        public const string Ru = "ru";
        public const string Uk = "uk";
        public const string Unknown = "other";

        // 47 physical keys, same order in all four strings (see README section 3).
        private const string EnUnshifted = "\u0060" + "1234567890-=qwertyuiop[]\\asdfghjkl;'zxcvbnm,./";
        private const string EnShifted   = "~!@#$%^&*()_+QWERTYUIOP{}|ASDFGHJKL:\"ZXCVBNM<>?";
        private const string RuUnshifted =
            "\u0451" + "1234567890-=" +
            "\u0439\u0446\u0443\u043a\u0435\u043d\u0433\u0448\u0449\u0437\u0445\u044a" +
            "\\" +
            "\u0444\u044b\u0432\u0430\u043f\u0440\u043e\u043b\u0434\u0436\u044d" +
            "\u044f\u0447\u0441\u043c\u0438\u0442\u044c\u0431\u044e.";
        private const string RuShifted =
            "\u0401!\"\u2116;%:?*()_+" +
            "\u0419\u0426\u0423\u041a\u0415\u041d\u0413\u0428\u0429\u0417\u0425\u042a" +
            "/" +
            "\u0424\u042b\u0412\u0410\u041f\u0420\u041e\u041b\u0414\u0416\u042d" +
            "\u042f\u0427\u0421\u041c\u0418\u0422\u042c\u0411\u042e,";

        // Ukrainian layout = Russian layout with these key/letter substitutions
        private const string RuExtraForUk = "\u0451\u0401\u044b\u042b\u044a\u042a\u044d\u042d";
        private const string UkExtra       = "\u0491\u0490\u0456\u0406\u0457\u0407\u0454\u0404";

        // per-layout letter sets (lower-case)
        private const string RuLetters = "\u0430\u0431\u0432\u0433\u0434\u0435\u0451\u0436\u0437\u0438\u0439\u043a\u043b\u043c\u043d\u043e\u043f\u0440\u0441\u0442\u0443\u0444\u0445\u0446\u0447\u0448\u0449\u044a\u044b\u044c\u044d\u044e\u044f";
        private const string UkLetters = "\u0430\u0431\u0432\u0433\u0491\u0434\u0435\u0454\u0436\u0437\u0438\u0456\u0457\u0439\u043a\u043b\u043c\u043d\u043e\u043f\u0440\u0441\u0442\u0443\u0444\u0445\u0446\u0447\u0448\u0449\u044c\u044e\u044f";
        private const string EnLetters = "abcdefghijklmnopqrstuvwxyz";

        private static readonly Dictionary<char, char> EnToRu = new Dictionary<char, char>();
        private static readonly Dictionary<char, char> RuToEn = new Dictionary<char, char>();
        private static readonly Dictionary<char, char> EnToUk = new Dictionary<char, char>();
        private static readonly Dictionary<char, char> UkToEn = new Dictionary<char, char>();
        private static readonly Dictionary<int, int> VkPositions = new Dictionary<int, int>();
        private static readonly HashSet<char> EnSet = new HashSet<char>(EnLetters.ToCharArray());
        private static readonly HashSet<char> RuSet = new HashSet<char>(RuLetters.ToCharArray());
        private static readonly HashSet<char> UkSet = new HashSet<char>(UkLetters.ToCharArray());

        static LayoutMap()
        {
            AddRows(EnUnshifted, RuUnshifted, EnToRu, RuToEn);
            AddRows(EnShifted, RuShifted, EnToRu, RuToEn);
            // uppercase letters are already covered by the shifted rows above
            BuildVkMap();
            // Ukrainian: copy RU table, then substitute the eight differing letters
            foreach (KeyValuePair<char, char> kv in EnToRu) EnToUk[kv.Key] = kv.Value;
            foreach (KeyValuePair<char, char> kv in RuToEn) UkToEn[kv.Key] = kv.Value;
            for (int i = 0; i < RuExtraForUk.Length; i++)
            {
                char ru = RuExtraForUk[i];
                char uk = UkExtra[i];
                char en;
                if (RuToEn.TryGetValue(ru, out en))
                {
                    EnToUk[en] = uk;
                    UkToEn.Remove(ru);
                    UkToEn[uk] = en;
                }
            }
        }

        // Virtual-key code -> index in the 47-key row tables above.
        private static void BuildVkMap()
        {
            VkPositions[0xC0] = 0;   // VK_OEM_3 (grave)
            int[] digits = new int[] { 0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x30 };
            for (int i = 0; i < digits.Length; i++) VkPositions[digits[i]] = 1 + i;
            VkPositions[0xBD] = 11;  // minus
            VkPositions[0xBB] = 12;  // equals
            int[] qrow = new int[] { 0x51, 0x57, 0x45, 0x52, 0x54, 0x59, 0x55, 0x49, 0x4F, 0x50 };
            for (int i = 0; i < qrow.Length; i++) VkPositions[qrow[i]] = 13 + i;
            VkPositions[0xDB] = 23;  // [
            VkPositions[0xDD] = 24;  // ]
            VkPositions[0xDC] = 25;  // backslash
            int[] arow = new int[] { 0x41, 0x53, 0x44, 0x46, 0x47, 0x48, 0x4A, 0x4B, 0x4C };
            for (int i = 0; i < arow.Length; i++) VkPositions[arow[i]] = 26 + i;
            VkPositions[0xBA] = 35;  // ;
            VkPositions[0xDE] = 36;  // '
            int[] zrow = new int[] { 0x5A, 0x58, 0x43, 0x56, 0x42, 0x4E, 0x4D };
            for (int i = 0; i < zrow.Length; i++) VkPositions[zrow[i]] = 37 + i;
            VkPositions[0xBC] = 44;  // ,
            VkPositions[0xBE] = 45;  // .
            VkPositions[0xBF] = 46;  // /
        }

        /// <summary>
        /// Translate a virtual-key code plus modifier state into the character the focused
        /// application will receive under <paramref name="layout"/>. Returns '\0' for keys
        /// we do not model (function keys, numpad, IME keys, ...).
        /// </summary>
        public static char CharForVk(int vk, bool shift, bool caps, string layout)
        {
            int pos;
            if (!VkPositions.TryGetValue(vk, out pos)) return '\0';
            return CharForPos(pos, shift, caps, layout);
        }

        /// <summary>v0.15.4: character produced by physical key <paramref name="pos"/>
        /// (index in the 47-key row tables) with the Shift/CapsLock state in a layout.</summary>
        public static char CharForPos(int pos, bool shift, bool caps, string layout)
        {
            if (pos < 0 || pos >= EnUnshifted.Length) return '\0';
            char enBase = EnUnshifted[pos];
            char enChar = shift ? EnShifted[pos] : enBase;
            char mapped = FromEnChar(enChar, layout);
            // CapsLock affects the letters of the ACTIVE layout.  In RU/UK the keys
            // ';', '[', ']', ',', '.', '`', '\'' are letters (\u0436 \u0445 \u044a \u0431 \u044e \u0451 \u044d),
            // so CapsLock must uppercase them too; checking only the EN base key
            // would return a lowercase letter for them.  Shift+CapsLock yields lower.
            if (caps && char.IsLetter(mapped))
            {
                mapped = char.IsUpper(mapped) ? char.ToLowerInvariant(mapped) : char.ToUpperInvariant(mapped);
            }
            return mapped;
        }

        /// <summary>v0.15.4: modifier bits stored per typed character.</summary>
        public const byte ModShift = 1;
        public const byte ModCaps = 2;

        public static byte Mod(bool shift, bool caps)
        {
            return (byte)((shift ? ModShift : 0) | (caps ? ModCaps : 0));
        }

        private static void AddPair(char en, char ru, Dictionary<char, char> a, Dictionary<char, char> b)
        {
            a[en] = ru;
            b[ru] = en;
        }

        private static void AddRows(string en, string ru, Dictionary<char, char> a, Dictionary<char, char> b)
        {
            if (en.Length != ru.Length)
                throw new InvalidOperationException("layout row length mismatch: " + en.Length + " vs " + ru.Length);
            for (int i = 0; i < en.Length; i++)
            {
                if (en[i] == ru[i]) continue; // identity keys need no entry
                AddPair(en[i], ru[i], a, b);
            }
        }

        // ------------------------------------------------------------------
        // v0.15: installed-layouts discovery.  Other() used to be hard-wired en->ru,
        // ru->en, uk->en; on a machine with EN+UK (no RU) a conversion from EN tried
        // to switch to RU and Windows silently added an EN-US layout. Now the target
        // is chosen from the layouts that are really installed.
        private static readonly object InstalledSync = new object();
        private static string[] _installedLayouts;   // null = not queried yet
        private static string[] _installedOverride;  // set by --selftest for determinism

        private static string[] QueryInstalledLayouts()
        {
            try
            {
                int n = Native.GetKeyboardLayoutList(0, null);
                if (n <= 0) return new string[0];
                IntPtr[] list = new IntPtr[n];
                n = Native.GetKeyboardLayoutList(n, list);
                List<string> res = new List<string>();
                for (int i = 0; i < n && i < list.Length; i++)
                {
                    string l = LayoutFromHkl(list[i]);
                    if (l != Unknown && !res.Contains(l)) res.Add(l);
                }
                return res.ToArray();
            }
            catch { return new string[0]; }
        }

        /// <summary>v0.15: re-read the installed keyboard layouts (cheap Win32 call, ~ms).</summary>
        public static void RefreshInstalledLayouts()
        {
            string[] found = QueryInstalledLayouts();
            lock (InstalledSync) _installedLayouts = found;
        }

        /// <summary>v0.15: layouts installed in the system as "en"/"ru"/"uk" (cached).</summary>
        public static string[] InstalledLayouts
        {
            get
            {
                lock (InstalledSync)
                {
                    if (_installedOverride != null) return (string[])_installedOverride.Clone();
                    if (_installedLayouts == null) _installedLayouts = QueryInstalledLayouts();
                    return (string[])_installedLayouts.Clone();
                }
            }
        }

        /// <summary>v0.15: pin the layout list for --selftest (null restores live discovery).</summary>
        public static void SetInstalledLayoutsForTest(string[] layouts)
        {
            lock (InstalledSync)
            {
                _installedOverride = layouts == null ? null : (string[])layouts.Clone();
            }
        }

        /// <summary>v0.15: choose the conversion target: the first candidate that is really
        /// installed; when none is known/installed fall back to the historical mapping.
        ///   en -> ru, uk   ru -> en, uk   uk -> en, ru</summary>
        public static string ChooseOther(string layout, string[] installed)
        {
            if (layout != En && layout != Ru && layout != Uk) return Unknown;
            string fallback = layout == En ? Ru : En;
            string first = layout == En ? Ru : En;
            string second = layout == En ? Uk : (layout == Ru ? Uk : Ru);
            if (installed != null && installed.Length > 0)
            {
                for (int i = 0; i < installed.Length; i++)
                {
                    string l = installed[i];
                    if (l == first || l == second) return l;
                }
            }
            return fallback;
        }

        public static string Other(string layout)
        {
            if (layout != En && layout != Ru && layout != Uk) return Unknown;
            string[] installed;
            lock (InstalledSync)
            {
                if (_installedOverride != null) installed = (string[])_installedOverride.Clone();
                else
                {
                    if (_installedLayouts == null) _installedLayouts = QueryInstalledLayouts();
                    installed = (string[])_installedLayouts.Clone();
                }
            }
            return ChooseOther(layout, installed);
        }

        public static char ToEnChar(char ch, string layout)
        {
            if (layout == En) return ch;
            if (layout == Ru) { char r; return RuToEn.TryGetValue(ch, out r) ? r : ch; }
            if (layout == Uk) { char r; return UkToEn.TryGetValue(ch, out r) ? r : ch; }
            return ch;
        }

        public static char FromEnChar(char ch, string layout)
        {
            if (layout == En) return ch;
            if (layout == Ru) { char r; return EnToRu.TryGetValue(ch, out r) ? r : ch; }
            if (layout == Uk) { char r; return EnToUk.TryGetValue(ch, out r) ? r : ch; }
            return ch;
        }

        /// <summary>Convert text typed under <paramref name="from"/> into what <paramref name="to"/> would produce for the same keys.</summary>
        public static string Convert(string text, string from, string to)
        {
            if (text == null || from == to || from == Unknown || to == Unknown) return text;
            StringBuilder sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                sb.Append(FromEnChar(ToEnChar(ch, from), to));
            }
            return sb.ToString();
        }

        /// <summary>v0.15.4: find the physical key index that produces <paramref name="ch"/>
        /// in <paramref name="layout"/> (letters and punctuation, both Shift states).</summary>
        public static bool TryFindKeyPos(char ch, string layout, out int pos)
        {
            pos = -1;
            if (layout != En && layout != Ru && layout != Uk) return false;
            char en = ToEnChar(ch, layout);
            pos = EnUnshifted.IndexOf(en);
            if (pos < 0) pos = EnShifted.IndexOf(en);
            return pos >= 0;
        }

        /// <summary>v0.15.4: convert with the real Shift/CapsLock state of each key.  This is
        /// exact for keys that are punctuation in one layout and a letter in the other: EN
        /// ';' + CapsLock is RU '\u0416', and toggling back gives ';' again (not ':').</summary>
        public static string ConvertWithModifiers(string text, string from, string to, byte[] mods)
        {
            if (text == null || from == to || from == Unknown || to == Unknown) return text;
            StringBuilder sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                int pos;
                if (mods != null && i < mods.Length && TryFindKeyPos(ch, from, out pos))
                {
                    bool shift = (mods[i] & ModShift) != 0;
                    bool caps = (mods[i] & ModCaps) != 0;
                    sb.Append(CharForPos(pos, shift, caps, to));
                }
                else
                {
                    sb.Append(FromEnChar(ToEnChar(ch, from), to));
                }
            }
            return sb.ToString();
        }

        /// <summary>v0.15.4: make the Shift bit agree with the visible case of every source
        /// letter (stuck-Shift fixes and converted buffers change the letter case, not the
        /// CapsLock state), keeping non-letter keys' real modifier bits.</summary>
        public static byte[] NormalizeMods(string text, byte[] mods)
        {
            int len = text == null ? 0 : text.Length;
            byte[] res = new byte[len];
            for (int i = 0; i < len; i++)
            {
                char c = text[i];
                byte m = mods != null && i < mods.Length ? mods[i] : (char.IsUpper(c) ? ModShift : (byte)0);
                if (char.IsLetter(c))
                {
                    bool caps = (m & ModCaps) != 0;
                    bool shift = char.IsUpper(c) ^ caps;
                    m = (byte)((shift ? ModShift : 0) | (caps ? ModCaps : 0));
                }
                res[i] = m;
            }
            return res;
        }

        public static byte[] ConcatMods(byte[] a, byte[] b)
        {
            int na = a == null ? 0 : a.Length;
            int nb = b == null ? 0 : b.Length;
            byte[] res = new byte[na + nb];
            if (a != null) Array.Copy(a, 0, res, 0, na);
            if (b != null) Array.Copy(b, 0, res, na, nb);
            return res;
        }

        public static byte[] AppendMod(byte[] a, byte mod)
        {
            int n = a == null ? 0 : a.Length;
            byte[] res = new byte[n + 1];
            if (a != null) Array.Copy(a, 0, res, 0, n);
            res[n] = mod;
            return res;
        }

        public static bool IsLetter(char ch, string layout)
        {
            char lower = char.ToLowerInvariant(ch);
            if (layout == En) return EnSet.Contains(lower);
            if (layout == Ru) return RuSet.Contains(lower);
            if (layout == Uk) return UkSet.Contains(lower);
            return false;
        }

        public static bool IsLetter(char ch)
        {
            char lower = char.ToLowerInvariant(ch);
            return EnSet.Contains(lower) || RuSet.Contains(lower) || UkSet.Contains(lower);
        }

        /// <summary>v0.15.3: a non-letter key in <paramref name="layout"/> that would
        /// produce a letter in the other layout.  In EN these are ';' (RU \u0436), '[' (\u0445),
        /// ']' (\u044a), ',' (\u0431), '.' (\u044e), '`' (\u0451), '\'' (\u044d) and their
        /// shifted forms.  Such a key is ambiguous: real punctuation in English text, but
        /// a letter in a Russian word typed while the EN layout is still active.</summary>
        public static bool IsAmbiguousLetterKey(char ch, string layout)
        {
            if (layout != En && layout != Ru && layout != Uk) return false;
            if (IsLetter(ch, layout)) return false;
            string other = Other(layout);
            if (other == Unknown || other == layout) return false;
            char mapped = FromEnChar(ToEnChar(ch, layout), other);
            return IsLetter(mapped, other);
        }

        /// <summary>Split text into runs of letters belonging to <paramref name="layout"/>; other characters separate runs.</summary>
        public static List<string> LetterRuns(string text, string layout)
        {
            List<string> runs = new List<string>();
            if (text == null) return runs;
            StringBuilder cur = new StringBuilder();
            for (int i = 0; i < text.Length; i++)
            {
                if (IsLetter(text[i], layout))
                {
                    cur.Append(text[i]);
                }
                else if (cur.Length > 0)
                {
                    runs.Add(cur.ToString());
                    cur.Length = 0;
                }
            }
            if (cur.Length > 0) runs.Add(cur.ToString());
            return runs;
        }

        public static int LetterCount(string text, string layout)
        {
            int n = 0;
            List<string> runs = LetterRuns(text, layout);
            for (int i = 0; i < runs.Count; i++) n += runs[i].Length;
            return n;
        }

        // ------------------------------------------------------------------
        //  active layout detection / switching
        // ------------------------------------------------------------------
        public static string LayoutFromHkl(IntPtr hkl)
        {
            long v = hkl.ToInt64();
            int langId = (int)(v & 0xFFFF);
            int primary = langId & 0x03FF;
            if (primary == 0x09) return En;
            if (primary == 0x19) return Ru;
            if (primary == 0x22) return Uk;
            return Unknown;
        }

        public static string ActiveLayout()
        {
            IntPtr hwnd = Native.GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return Unknown;
            return LayoutForWindow(hwnd);
        }

        public static string LayoutForWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return Unknown;
            uint pid;
            uint tid = Native.GetWindowThreadProcessId(hwnd, out pid);
            if (tid == 0) return Unknown;
            return LayoutFromHkl(Native.GetKeyboardLayout(tid));
        }

        public static string KlidForLayout(string layout)
        {
            if (layout == En) return "00000409";
            if (layout == Ru) return "00000419";
            if (layout == Uk) return "00000422";
            return null;
        }

        /// <summary>v0.15: HKL of an ALREADY INSTALLED layout with the requested primary language
        /// (en-US, en-GB, ... all match "en"). Returns IntPtr.Zero when none is installed.</summary>
        public static IntPtr FindInstalledHkl(string layout)
        {
            try
            {
                int n = Native.GetKeyboardLayoutList(0, null);
                if (n <= 0) return IntPtr.Zero;
                IntPtr[] list = new IntPtr[n];
                n = Native.GetKeyboardLayoutList(n, list);
                for (int i = 0; i < n && i < list.Length; i++)
                {
                    if (LayoutFromHkl(list[i]) == layout) return list[i];
                }
            }
            catch { }
            return IntPtr.Zero;
        }

        /// <summary>Ask the focused window to switch to <paramref name="layout"/> (WM_INPUTLANGCHANGEREQUEST).
        /// v0.15: uses the HKL of a layout that is already installed (EN-GB stays EN-GB instead of
        /// loading an extra EN-US); LoadKeyboardLayout is only a fallback when none is installed.</summary>
        public static bool SwitchActiveLayout(string layout)
        {
            if (layout != En && layout != Ru && layout != Uk) return false;
            IntPtr hkl = FindInstalledHkl(layout);
            if (hkl == IntPtr.Zero)
            {
                string klid = KlidForLayout(layout);
                if (klid == null) return false;
                hkl = Native.LoadKeyboardLayout(klid, Native.KLF_ACTIVATE);
                if (hkl == IntPtr.Zero) return false;
            }
            IntPtr hwnd = Native.GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return false;
            bool posted = Native.PostMessage(hwnd, (uint)Native.WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, hkl);
            return posted;
        }
    }
}
