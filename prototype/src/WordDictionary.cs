// WordDictionary.cs -- normalization and matching for the user word dictionary (v0.8, v0.11).
//
// Two lists live in config.json:
//   userWords[]    -- words the user added manually (names, brands, abbreviations);
//                     they are NEVER auto-converted (and if the CONVERTED form is a
//                     user word, the word is converted: "user-word-target").
//   learnedWords[] -- words learned automatically from the user undoing an
//                     auto-correction with the double Left Shift gesture.
//
// Every entry is stored normalized: lowercase + trim (the documented normalization).
// Matching also accepts the "word key" of the typed text (normalized text without
// leading/trailing non-letter characters), so a learned "ghbdtn" (learned after an
// auto-converted "ghbdtn?" punctuation run) also suppresses the next plain "ghbdtn".
//
// v0.11 -- WORD FORMS.  Entries are matched by their stem (src/Stemmer.cs: Snowball
// Russian + Porter English) as well as exactly, so adding "Ivan" also protects
// "Ivana"/"Ivanu"/"Ivanom"/"Ivane" and "swift" protects "swifts".  Stems are computed
// on the fly and memoized; SyncFromConfig() clears the memo and pre-computes the stems
// of the whole dictionary, so a settings save or a config reload starts from a warm
// cache.  Compatibility rules keep the old semantics intact:
//   * exact match always wins and is checked first;
//   * single letters and digit-only entries are matched EXACTLY only (no stemming), so
//     "a"/"i"/"7"/"42" behave exactly as before.
using System;
using System.Collections.Generic;

namespace KeyFlow
{
    public static class WordDictionary
    {
        /// <summary>Longest single word we keep in userWords/learnedWords.</summary>
        public const int MaxWordLength = 64;

        /// <summary>Safety cap for the automatically learned list (keeps config.json bounded).</summary>
        public const int MaxLearnedWords = 2000;

        /// <summary>Safety cap for the manually edited list.</summary>
        public const int MaxUserWords = 5000;

        /// <summary>lowercase + trim -- the documented normalization of userWords/learnedWords.</summary>
        public static string Normalize(string word)
        {
            return (word == null ? "" : word).Trim().ToLowerInvariant();
        }

        /// <summary>Normalized text without leading/trailing non-letter/non-digit characters.</summary>
        public static string Key(string text)
        {
            string s = Normalize(text);
            int start = 0;
            int end = s.Length;
            while (start < end && !char.IsLetterOrDigit(s[start])) start++;
            while (end > start && !char.IsLetterOrDigit(s[end - 1])) end--;
            return s.Substring(start, end - start);
        }

        private static bool HasLetters(string text)
        {
            if (text == null) return false;
            for (int i = 0; i < text.Length; i++)
                if (char.IsLetter(text[i])) return true;
            return false;
        }

        /// <summary>True when <paramref name="text"/> (or its word key) is listed in
        /// <paramref name="words"/> by EXACT normalized match (v0.8 semantics).</summary>
        public static bool Contains(List<string> words, string text)
        {
            if (words == null || words.Count == 0 || text == null) return false;
            string normal = Normalize(text);
            if (normal.Length == 0) return false;
            string key = Key(text);
            for (int i = 0; i < words.Count; i++)
            {
                string w = words[i];
                if (w == null) continue;
                if (string.Equals(w, normal, StringComparison.Ordinal)) return true;
                if (key.Length > 0 && string.Equals(w, key, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        /// <summary>v0.11: exact match first, then a STEM match (lowercase, "yo" folded to
        /// "ye").  Single letters and digit-only entries are matched exactly only, so the
        /// old behavior for them is preserved.</summary>
        public static bool ContainsStem(List<string> words, string text)
        {
            if (words == null || words.Count == 0 || text == null) return false;
            if (Contains(words, text)) return true;
            string key = Key(text);
            if (key.Length < 2 || !HasLetters(key)) return false;
            string targetStem = StemOf(key);
            if (targetStem.Length == 0) return false;
            for (int i = 0; i < words.Count; i++)
            {
                string w = words[i];
                if (w == null || w.Length < 2 || !HasLetters(w)) continue;
                if (Stemmer.StemsMatch(targetStem, StemOf(w))) return true;
            }
            return false;
        }

        /// <summary>v0.11: true when two words share a stem (the vocabulary forms of one
        /// word, with the documented one-letter prefix tolerance of <see cref="Stemmer"/>).</summary>
        public static bool StemMatches(string wordA, string wordB)
        {
            if (wordA == null || wordB == null) return false;
            return Stemmer.StemsMatch(StemOf(wordA), StemOf(wordB));
        }

        /// <summary>v0.11: memoized stem of one dictionary word (normalized first).</summary>
        public static string StemOf(string word)
        {
            return Stemmer.Stem(word);
        }

        /// <summary>v0.11: clear the stem memo and pre-compute the stems of every entry of
        /// the current config dictionaries. Called by Detector.SyncFromConfig() after a
        /// settings save, a config reload or a newly learned word.</summary>
        public static void SyncFromConfig(AppConfig config)
        {
            Stemmer.ClearCache();
            if (config == null) return;
            Prime(config.UserWords);
            Prime(config.LearnedWords);
        }

        private static void Prime(List<string> words)
        {
            if (words == null) return;
            for (int i = 0; i < words.Count; i++)
            {
                string w = words[i];
                if (w == null || w.Length == 0 || w.Length > MaxWordLength) continue;
                StemOf(w);
            }
        }
    }
}
