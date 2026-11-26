// CaseCycler.cs -- selection case cycling for the "cycle case of selection" hotkey (v0.12).
//
// Pure module: no Win32, no I/O, no state -- fully covered by --selftest.
//
// The hotkey walks the selected text through three states in a circle:
//   "privet mir"  ->  "Privet Mir"  ->  "PRIVET MIR"  ->  "privet mir"  -> ...
// i.e. Lower -> Title -> Upper -> Lower.  Only letters change; digits, punctuation and
// whitespace are preserved byte for byte.  Title case uppercases the first letter of the
// text and the first letter after every non-letter, and lowercases every other letter.
//
// Mixed/unknown text (e.g. "PrIvEt") is mapped to Title on the first press.  Text without
// any letters has no case, so Next() returns it unchanged and the caller treats it as a
// no-op (this is why "123!?" never changes).
using System;

namespace KeyFlow
{
    public static class CaseCycler
    {
        public const int StateLower = 0;
        public const int StateTitle = 1;
        public const int StateUpper = 2;
        /// <summary>Mixed case that matches none of the three canonical states.</summary>
        public const int StateUnknown = -1;

        /// <summary>True when the text contains at least one letter (Unicode-aware).</summary>
        public static bool HasLetters(string text)
        {
            if (text == null) return false;
            for (int i = 0; i < text.Length; i++)
                if (char.IsLetter(text[i])) return true;
            return false;
        }

        /// <summary>Rewrite all letters of the text in the requested state; non-letters are kept as-is.</summary>
        public static string Apply(string text, int state)
        {
            if (string.IsNullOrEmpty(text)) return text == null ? "" : text;
            char[] chars = new char[text.Length];
            bool atWordStart = true;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (!char.IsLetter(ch))
                {
                    chars[i] = ch;
                    atWordStart = true;
                    continue;
                }
                if (state == StateUpper) chars[i] = char.ToUpperInvariant(ch);
                else if (state == StateLower) chars[i] = char.ToLowerInvariant(ch);
                else chars[i] = atWordStart ? char.ToUpperInvariant(ch) : char.ToLowerInvariant(ch);
                atWordStart = false;
            }
            return new string(chars);
        }

        /// <summary>Canonical state of the text: Lower, Title, Upper, or Unknown for mixed case.</summary>
        public static int Detect(string text)
        {
            if (!HasLetters(text)) return StateUnknown;
            if (string.Equals(text, Apply(text, StateUpper), StringComparison.Ordinal)) return StateUpper;
            if (string.Equals(text, Apply(text, StateTitle), StringComparison.Ordinal)) return StateTitle;
            if (string.Equals(text, Apply(text, StateLower), StringComparison.Ordinal)) return StateLower;
            return StateUnknown;
        }

        /// <summary>The next state in the circle for the current text.  Returns the text itself
        /// when it has no letters (nothing to change).</summary>
        public static string Next(string text)
        {
            if (!HasLetters(text)) return text;
            int current = Detect(text);
            if (current == StateUnknown) return Apply(text, StateTitle);
            int next = current == StateLower ? StateTitle
                     : current == StateTitle ? StateUpper
                     : StateLower;
            // A single-letter selection (or text where Title and Upper coincide) must still
            // change on every press: skip a state whose result equals the current text.
            string result = Apply(text, next);
            if (!string.Equals(result, text, StringComparison.Ordinal)) return result;
            int fallback = next == StateTitle ? StateUpper : next == StateUpper ? StateLower : StateTitle;
            return Apply(text, fallback);
        }

        /// <summary>Human-readable state name for logs/tests.</summary>
        public static string StateName(int state)
        {
            if (state == StateLower) return "lower";
            if (state == StateTitle) return "title";
            if (state == StateUpper) return "upper";
            return "mixed";
        }
    }
}
