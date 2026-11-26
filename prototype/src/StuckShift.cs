// StuckShift.cs -- "stuck Shift" case normalization (v0.11).
//
// A real typo: the user holds Shift one keystroke too long and types "SLovo" instead of
// "Slovo" (the first two letters end up uppercase).
//
// Rule (deliberately conservative): a word is a candidate only when it matches
//   ^<Upper><Upper><lower>+$
// i.e. EXACTLY two uppercase letters followed by at least one lowercase letter, all
// letters.  All-caps abbreviations ("SShA" i.e. "USA" in Russian), normal capitalized
// words ("Hello") and CamelCase ("McDonald") are never touched.  The candidate is fixed
// only when its lowercase form is a known word of the CURRENT keyboard layout (the 30k
// language dictionary); the caller provides that lookup, so this module stays free of
// Win32/model dependencies and is fully covered by --selftest.
using System;

namespace KeyFlow
{
    public static class StuckShift
    {
        /// <summary>Shortest candidate: two uppercase letters plus at least one lowercase.</summary>
        public const int MinLength = 3;

        /// <summary>Longest word considered (the word buffer never holds more).</summary>
        public const int MaxLength = 64;

        /// <summary>
        /// Return the corrected text ("SLovo" -> "Slovo") or null when the word is not a
        /// stuck-Shift candidate. <paramref name="isKnownWord"/> receives
        /// (candidate, layout) and answers whether the candidate is a known word of that
        /// layout's 30k dictionary.  Never throws on a null callback.
        /// </summary>
        public static string Suggest(string word, string layout, Func<string, string, bool> isKnownWord)
        {
            if (string.IsNullOrEmpty(word) || word.Length < MinLength || word.Length > MaxLength) return null;
            if (!char.IsLetter(word[0]) || !char.IsLetter(word[1])) return null;
            if (!char.IsUpper(word[0]) || !char.IsUpper(word[1])) return null;
            for (int i = 2; i < word.Length; i++)
                if (!char.IsLower(word[i])) return null;
            string fixedText = word.Substring(0, 1) + char.ToLowerInvariant(word[1]) + word.Substring(2);
            if (string.Equals(fixedText, word, StringComparison.Ordinal)) return null;
            if (isKnownWord == null) return null;
            if (!isKnownWord(fixedText.ToLowerInvariant(), layout)) return null;
            return fixedText;
        }
    }
}
