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
//
// v0.15 -- O(1) LOOKUP.  v0.14 walked the whole List<string> twice per candidate word
// (up to 7000 entries with a stemmer call each).  Each list now has a cached index:
// a HashSet of exact entries, a HashSet of precomputed stems and a HashSet of stems
// without their last letter (the one-letter prefix tolerance of Stemmer.StemsMatch).
// The index is rebuilt automatically when the list instance, its Count or its last
// entry changes; SyncFromConfig() warms it.  The matching semantics are unchanged.
//
// v0.15.1 -- WEAK KEYS.  The index cache used Dictionary<List<string>, WordIndex>: the key
// kept the old list (and its index) alive forever after a config reload replaced the lists.
// It is now a ConditionalWeakTable, so an index lives exactly as long as its list;
// SyncFromConfig() still rebuilds the indexes of the current lists.  CachedIndexCount is
// diagnostics only (kept through weak references, because .NET Framework 4.8 cannot
// enumerate a ConditionalWeakTable).
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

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

        private sealed class WordIndex
        {
            public int Count;
            public string Last;
            public HashSet<string> Exact;        // raw entries, as stored (old exact-match semantics)
            public HashSet<string> Stems;        // StemOf(entry) for entries with >= 2 chars and a letter
            public HashSet<string> StemPrefixes; // stem without its last char (len >= MinPrefixMatch)
        }

        private static readonly object IndexSync = new object();
        // v0.15.1: weak keys -- an index never keeps its List<string> alive.
        private static readonly ConditionalWeakTable<List<string>, WordIndex> Indexes =
            new ConditionalWeakTable<List<string>, WordIndex>();
        // CachedIndexCount diagnostics: weak references to the values (CWT is not enumerable
        // on .NET Framework 4.8).  Values live as long as their keys, so this counts live indexes.
        private static readonly List<WeakReference> IndexRefs = new List<WeakReference>();

        private static WordIndex BuildIndex(List<string> words)
        {
            string[] copy;
            int count = words.Count;
            copy = new string[count];
            words.CopyTo(copy);
            WordIndex idx = new WordIndex();
            idx.Count = count;
            idx.Last = count > 0 ? copy[count - 1] : null;
            idx.Exact = new HashSet<string>(StringComparer.Ordinal);
            idx.Stems = new HashSet<string>(StringComparer.Ordinal);
            idx.StemPrefixes = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            {
                string w = copy[i];
                if (w == null) continue;
                idx.Exact.Add(w);
                if (w.Length < 2 || !HasLetters(w)) continue;
                string stem = StemOf(w);
                if (stem.Length == 0) continue;
                idx.Stems.Add(stem);
                if (stem.Length - 1 >= Stemmer.MinPrefixMatch)
                    idx.StemPrefixes.Add(stem.Substring(0, stem.Length - 1));
            }
            return idx;
        }

        /// <summary>Return the cached index for this list, rebuilding it when the list was
        /// replaced, appended to or its last entry changed (the only live mutation in Config).</summary>
        private static WordIndex GetIndex(List<string> words)
        {
            if (words == null) return null;
            lock (IndexSync)
            {
                WordIndex idx;
                if (Indexes.TryGetValue(words, out idx))
                {
                    int count = words.Count;
                    if (idx.Count == count)
                    {
                        if (count == 0) return idx;
                        string last = words[count - 1];
                        if (ReferenceEquals(last, idx.Last) || string.Equals(last, idx.Last, StringComparison.Ordinal))
                            return idx;
                    }
                }
                idx = BuildIndex(words);
                StoreIndexLocked(words, idx);
                return idx;
            }
        }

        /// <summary>Replace the cached index of one list (a CWT has no indexer) and remember a
        /// weak reference to it for CachedIndexCount. Caller holds IndexSync.</summary>
        private static void StoreIndexLocked(List<string> words, WordIndex idx)
        {
            Indexes.Remove(words);
            Indexes.Add(words, idx);
            for (int i = IndexRefs.Count - 1; i >= 0; i--)
                if (!IndexRefs[i].IsAlive) IndexRefs.RemoveAt(i);
            IndexRefs.Add(new WeakReference(idx));
        }

        /// <summary>True when <paramref name="text"/> (or its word key) is listed in
        /// <paramref name="words"/> by EXACT normalized match (v0.8 semantics), O(1).</summary>
        public static bool Contains(List<string> words, string text)
        {
            if (words == null || text == null) return false;
            string normal = Normalize(text);
            if (normal.Length == 0) return false;
            WordIndex idx = GetIndex(words);
            if (idx == null || idx.Exact.Count == 0) return false;
            if (idx.Exact.Contains(normal)) return true;
            string key = Key(text);
            return key.Length > 0 && idx.Exact.Contains(key);
        }

        /// <summary>v0.15: O(1) equivalent of Stemmer.StemsMatch over every indexed stem.</summary>
        private static bool IndexStemMatches(WordIndex idx, string targetStem)
        {
            if (targetStem.Length == 0) return false;
            if (idx.Stems.Contains(targetStem)) return true;
            // dictionary stem is one letter SHORTER than the target and still >= MinPrefixMatch
            if (targetStem.Length - 1 >= Stemmer.MinPrefixMatch
                && idx.Stems.Contains(targetStem.Substring(0, targetStem.Length - 1)))
                return true;
            // dictionary stem is one letter LONGER and starts with the target stem
            if (targetStem.Length >= Stemmer.MinPrefixMatch && idx.StemPrefixes.Contains(targetStem))
                return true;
            return false;
        }

        /// <summary>v0.11: exact match first, then a STEM match (lowercase, "yo" folded to
        /// "ye").  Single letters and digit-only entries are matched exactly only, so the
        /// old behavior for them is preserved. v0.15: O(1) through the cached index.</summary>
        public static bool ContainsStem(List<string> words, string text)
        {
            if (words == null || text == null) return false;
            if (words.Count == 0) return false;
            if (Contains(words, text)) return true;
            string key = Key(text);
            if (key.Length < 2 || !HasLetters(key)) return false;
            WordIndex idx = GetIndex(words);
            if (idx == null) return false;
            string targetStem = StemOf(key);
            if (targetStem.Length == 0) return false;
            return IndexStemMatches(idx, targetStem);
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
            // v0.15: build (or refresh) the O(1) indexes while we are on the config path
            lock (IndexSync)
            {
                if (config.UserWords != null) StoreIndexLocked(config.UserWords, BuildIndex(config.UserWords));
                if (config.LearnedWords != null) StoreIndexLocked(config.LearnedWords, BuildIndex(config.LearnedWords));
            }
        }

        /// <summary>v0.15: diagnostics -- number of indexes currently cached.</summary>
        public static int CachedIndexCount
        {
            get
            {
                lock (IndexSync)
                {
                    int live = 0;
                    for (int i = 0; i < IndexRefs.Count; i++) if (IndexRefs[i].IsAlive) live++;
                    return live;
                }
            }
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
