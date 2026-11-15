// WordDictionary.cs -- normalization and matching for the user word dictionary (v0.8).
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

        /// <summary>True when <paramref name="text"/> (or its word key) is listed in <paramref name="words"/>.</summary>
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
    }
}
