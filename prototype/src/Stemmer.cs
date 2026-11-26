// Stemmer.cs -- clean, dependency-free stemming for the user word dictionary (v0.11).
//
// Two published algorithms are implemented from scratch, without any Win32, I/O or
// third-party dependency -- only strings and arrays, so the module is fully covered by
// --selftest:
//
//   * Russian: the Snowball Russian stemmer.  Implemented directly from the published
//     rule list (https://snowballstem.org/algorithms/russian/stemmer.html):
//     the RV / R2 regions, PERFECTIVE GERUND, REFLEXIVE, ADJECTIVAL (an ADJECTIVE ending
//     optionally preceded by a PARTICIPLE ending), VERB, NOUN, the trailing -i step, the
//     DERIVATIONAL -ost' ending inside R2 and the final tidy-up step (SUPERLATIVE,
//     undouble "n", soft sign).  It is validated in --selftest against 120 word/stem
//     pairs copied from the official Snowball sample vocabulary
//     (testdata/stemmer_ru.tsv), so it is the real published algorithm and not an
//     approximation.
//   * English: the Porter (1980) stemmer, steps 1a-5b.  Needed so that a dictionary
//     entry "swift" also protects "swifts" and "running" protects "runs".
//
// Normalization is lowercase + "yo" -> "ye" (the 30k frequency lists often store only the
// plain "ye" spelling).  Stem() only stems pure Russian (Cyrillic) or pure English (ASCII
// letter) words; anything else (digits, mixed "C++", "ivan2", phrases with a space) is
// returned unchanged, which keeps single letters and digits on exact matching.
//
// Matching tolerance: two stems match when they are equal, or when the shorter one is at
// least Stemmer.MinPrefixMatch letters long, is a prefix of the longer one, and the stems
// differ by at most one letter.  Snowball deliberately strips short endings very
// aggressively: "ivan" -> "iva", but "ivanu" / "ivanom" / "ivane" -> "ivan".  The
// one-letter tolerance makes every form of the added word protected while still keeping
// "iva" (-> "iv") away from "ivan".  See WordDictionary.StemMatches.
using System;
using System.Collections.Generic;

namespace KeyFlow
{
    public static class Stemmer
    {
        /// <summary>Shorter stem must have at least this many letters for a prefix match.</summary>
        public const int MinPrefixMatch = 3;

        /// <summary>A prefix match may differ from the longer stem by at most this many letters.</summary>
        public const int MaxPrefixDifference = 1;

        /// <summary>Bound for the stem memo cache (words a user dictionary can hold).</summary>
        public const int MaxCacheEntries = 20000;

        private static readonly Dictionary<string, string> Cache =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly object CacheSync = new object();

        // ------------------------------------------------------------------
        //  public API
        // ------------------------------------------------------------------
        /// <summary>lowercase + U+0451 (yo) -> U+0435 (ye). The documented normalization.</summary>
        public static string Normalize(string word)
        {
            if (string.IsNullOrEmpty(word)) return "";
            char[] chars = word.ToLowerInvariant().ToCharArray();
            for (int i = 0; i < chars.Length; i++)
                if (chars[i] == '\u0451') chars[i] = '\u0435';
            return new string(chars);
        }

        /// <summary>Stem a word: Russian Snowball for Cyrillic words, Porter for ASCII words,
        /// unchanged normalized text otherwise. Results are memoized.</summary>
        public static string Stem(string word)
        {
            string normal = Normalize(word);
            if (normal.Length == 0) return "";
            string cached;
            lock (CacheSync)
            {
                if (Cache.TryGetValue(normal, out cached)) return cached;
            }
            string stem;
            if (IsAllCyrillicLetters(normal)) stem = Russian(normal);
            else if (IsAllAsciiLetters(normal)) stem = English(normal);
            else stem = normal;
            lock (CacheSync)
            {
                if (Cache.Count >= MaxCacheEntries) Cache.Clear();
                Cache[normal] = stem;
            }
            return stem;
        }

        /// <summary>Drop the memo cache (called when the dictionaries are reloaded).</summary>
        public static void ClearCache()
        {
            lock (CacheSync) { Cache.Clear(); }
        }

        /// <summary>True when two stems refer to the same word (equality or the documented
        /// one-letter prefix tolerance). See the header comment.</summary>
        public static bool StemsMatch(string stemA, string stemB)
        {
            if (string.IsNullOrEmpty(stemA) || string.IsNullOrEmpty(stemB)) return false;
            if (string.Equals(stemA, stemB, StringComparison.Ordinal)) return true;
            string shorter = stemA.Length <= stemB.Length ? stemA : stemB;
            string longer = stemA.Length <= stemB.Length ? stemB : stemA;
            if (shorter.Length < MinPrefixMatch) return false;
            if (longer.Length - shorter.Length > MaxPrefixDifference) return false;
            for (int i = 0; i < shorter.Length; i++)
                if (shorter[i] != longer[i]) return false;
            return true;
        }

        public static string StemMatchKey(string word)
        {
            return Stem(word);
        }

        // ------------------------------------------------------------------
        //  script detection
        // ------------------------------------------------------------------
        private static bool IsCyrillicLetter(char c)
        {
            return c >= '\u0400' && c <= '\u04FF';
        }

        private static bool IsAsciiLetter(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
        }

        private static bool IsAllCyrillicLetters(string s)
        {
            for (int i = 0; i < s.Length; i++) if (!IsCyrillicLetter(s[i])) return false;
            return s.Length > 0;
        }

        private static bool IsAllAsciiLetters(string s)
        {
            for (int i = 0; i < s.Length; i++) if (!IsAsciiLetter(s[i])) return false;
            return s.Length > 0;
        }

        // ------------------------------------------------------------------
        //  Russian Snowball stemmer
        // ------------------------------------------------------------------
        private static bool IsRussianVowel(char c)
        {
            return c == '\u0430' || c == '\u0435' || c == '\u0438' || c == '\u043E'
                || c == '\u0443' || c == '\u044B' || c == '\u044D' || c == '\u044E'
                || c == '\u044F';
        }

        private static bool IsAfterAJ(char c)
        {
            return c == '\u0430' || c == '\u044F';
        }
        private static readonly string[] GerundGroup2 = new string[]
        {
            "\u0438\u0432",
            "\u0438\u0432\u0448\u0438",
            "\u0438\u0432\u0448\u0438\u0441\u044C",
            "\u044B\u0432",
            "\u044B\u0432\u0448\u0438",
            "\u044B\u0432\u0448\u0438\u0441\u044C"
        };

        private static readonly string[] GerundGroup1 = new string[]
        {
            "\u0432",
            "\u0432\u0448\u0438",
            "\u0432\u0448\u0438\u0441\u044C"
        };

        private static readonly string[] AdjectiveEndings = new string[]
        {
            "\u0435\u0435",
            "\u0438\u0435",
            "\u044B\u0435",
            "\u043E\u0435",
            "\u0438\u043C\u0438",
            "\u044B\u043C\u0438",
            "\u0435\u0439",
            "\u0438\u0439",
            "\u044B\u0439",
            "\u043E\u0439",
            "\u0435\u043C",
            "\u0438\u043C",
            "\u044B\u043C",
            "\u043E\u043C",
            "\u0435\u0433\u043E",
            "\u043E\u0433\u043E",
            "\u0435\u043C\u0443",
            "\u043E\u043C\u0443",
            "\u0438\u0445",
            "\u044B\u0445",
            "\u0443\u044E",
            "\u044E\u044E",
            "\u0430\u044F",
            "\u044F\u044F",
            "\u043E\u044E",
            "\u0435\u044E"
        };

        private static readonly string[] ParticipleGroup1 = new string[]
        {
            "\u0435\u043C",
            "\u043D\u043D",
            "\u0432\u0448",
            "\u044E\u0449",
            "\u0449"
        };

        private static readonly string[] ParticipleGroup2 = new string[]
        {
            "\u0438\u0432\u0448",
            "\u044B\u0432\u0448",
            "\u0443\u044E\u0449"
        };

        private static readonly string[] ReflexiveEndings = new string[]
        {
            "\u0441\u044F",
            "\u0441\u044C"
        };

        private static readonly string[] VerbGroup1 = new string[]
        {
            "\u043B\u0430",
            "\u043D\u0430",
            "\u0435\u0442\u0435",
            "\u0439\u0442\u0435",
            "\u043B\u0438",
            "\u0439",
            "\u043B",
            "\u0435\u043C",
            "\u043D",
            "\u043B\u043E",
            "\u043D\u043E",
            "\u0435\u0442",
            "\u044E\u0442",
            "\u043D\u044B",
            "\u0442\u044C",
            "\u0435\u0448\u044C",
            "\u043D\u043D\u043E"
        };

        private static readonly string[] VerbGroup2 = new string[]
        {
            "\u0438\u043B\u0430",
            "\u044B\u043B\u0430",
            "\u0435\u043D\u0430",
            "\u0435\u0439\u0442\u0435",
            "\u0443\u0439\u0442\u0435",
            "\u0438\u0442\u0435",
            "\u0438\u043B\u0438",
            "\u044B\u043B\u0438",
            "\u0435\u0439",
            "\u0443\u0439",
            "\u0438\u043B",
            "\u044B\u043B",
            "\u0438\u043C",
            "\u044B\u043C",
            "\u0435\u043D",
            "\u0438\u043B\u043E",
            "\u044B\u043B\u043E",
            "\u0435\u043D\u043E",
            "\u044F\u0442",
            "\u0443\u0435\u0442",
            "\u0443\u044E\u0442",
            "\u0438\u0442",
            "\u044B\u0442",
            "\u0435\u043D\u044B",
            "\u0438\u0442\u044C",
            "\u044B\u0442\u044C",
            "\u0438\u0448\u044C",
            "\u0443\u044E",
            "\u044E"
        };

        private static readonly string[] NounEndings = new string[]
        {
            "\u0430",
            "\u0435\u0432",
            "\u043E\u0432",
            "\u0438\u0435",
            "\u044C\u0435",
            "\u0435",
            "\u0438\u044F\u043C\u0438",
            "\u044F\u043C\u0438",
            "\u0430\u043C\u0438",
            "\u0435\u0438",
            "\u0438\u0438",
            "\u0438",
            "\u0438\u0435\u0439",
            "\u0435\u0439",
            "\u043E\u0439",
            "\u0438\u0439",
            "\u0439",
            "\u0438\u044F\u043C",
            "\u044F\u043C",
            "\u0438\u0435\u043C",
            "\u0435\u043C",
            "\u0430\u043C",
            "\u043E\u043C",
            "\u043E",
            "\u0443",
            "\u0430\u0445",
            "\u0438\u044F\u0445",
            "\u044F\u0445",
            "\u044B",
            "\u044C",
            "\u0438\u044E",
            "\u044C\u044E",
            "\u044E",
            "\u0438\u044F",
            "\u044C\u044F",
            "\u044F"
        };

        private static readonly string[] DerivationalEndings = new string[]
        {
            "\u043E\u0441\u0442\u044C",
            "\u043E\u0441\u0442"
        };

        private static readonly string[] SuperlativeEndings = new string[]
        {
            "\u0435\u0439\u0448\u0435",
            "\u0435\u0439\u0448"
        };

        /// <summary>The Snowball Russian stemmer (see the header comment). Input must already
        /// be normalized (lowercase, "yo" folded to "ye"); use <see cref="Stem"/> in production.</summary>
        public static string Russian(string word)
        {
            string s = Normalize(word);
            int rv, r2;
            MarkRegions(s, out rv, out r2);

            // ---- step 1: perfective gerund, otherwise reflexive + adjectival/verb/noun ----
            string ending = Longest(s, GerundGroup2, rv, false);
            string ending1 = Longest(s, GerundGroup1, rv, true);
            if (ending1 != null && (ending == null || ending1.Length > ending.Length)) ending = ending1;
            if (ending != null)
            {
                s = Strip(s, ending);
            }
            else
            {
                // try to remove a reflexive ending (no-op when absent)
                string reflexive = Longest(s, ReflexiveEndings, rv, false);
                if (reflexive != null) s = Strip(s, reflexive);

                // (1) adjectival: an adjective ending, optionally preceded by a participle
                string adjective = Longest(s, AdjectiveEndings, rv, false);
                if (adjective != null)
                {
                    s = Strip(s, adjective);
                    string participle = Longest(s, ParticipleGroup2, rv, false);
                    string participle1 = Longest(s, ParticipleGroup1, rv, true);
                    if (participle1 != null && (participle == null || participle1.Length > participle.Length))
                        participle = participle1;
                    if (participle != null) s = Strip(s, participle);
                }
                else
                {
                    // (2) verb
                    string verb = Longest(s, VerbGroup2, rv, false);
                    string verb1 = Longest(s, VerbGroup1, rv, true);
                    if (verb1 != null && (verb == null || verb1.Length > verb.Length)) verb = verb1;
                    if (verb != null)
                    {
                        s = Strip(s, verb);
                    }
                    else
                    {
                        // (3) noun
                        string noun = Longest(s, NounEndings, rv, false);
                        if (noun != null) s = Strip(s, noun);
                    }
                }
            }

            // ---- step 2: a trailing "i" ----
            if (EndsIn(s, "\u0438", rv)) s = Strip(s, "\u0438");

            // ---- step 3: derivational ending, entirely inside R2 ----
            string derivational = Longest(s, DerivationalEndings, r2, false);
            if (derivational != null) s = Strip(s, derivational);

            // ---- step 4: tidy up -- superlative, undouble "n", soft sign ----
            string superlative = Longest(s, SuperlativeEndings, rv, false);
            if (superlative != null)
            {
                s = Strip(s, superlative);
                s = UndoubleN(s, rv);
            }
            else
            {
                string undoubled = UndoubleN(s, rv);
                if (!string.Equals(undoubled, s, StringComparison.Ordinal)) s = undoubled;
                else if (EndsIn(s, "\u044C", rv)) s = Strip(s, "\u044C");
            }
            return s;
        }

        /// <summary>RV = after the first vowel; R2 = after the first non-vowel following a vowel in R1.</summary>
        private static void MarkRegions(string s, out int rv, out int r2)
        {
            int n = s.Length;
            rv = n;
            for (int i = 0; i < n; i++)
            {
                if (IsRussianVowel(s[i])) { rv = i + 1; break; }
            }
            int r1 = n;
            for (int i = 0; i + 1 < n; i++)
            {
                if (IsRussianVowel(s[i]) && !IsRussianVowel(s[i + 1])) { r1 = i + 2; break; }
            }
            r2 = n;
            for (int i = r1; i + 1 < n; i++)
            {
                if (IsRussianVowel(s[i]) && !IsRussianVowel(s[i + 1])) { r2 = i + 2; break; }
            }
        }

        /// <summary>Longest ending from the class that ends <paramref name="s"/> and starts at or
        /// after <paramref name="minStart"/>; group 1 endings additionally need a preceding a/ya
        /// that is itself inside the region.</summary>
        private static string Longest(string s, string[] endings, int minStart, bool afterAJ)
        {
            string best = null;
            for (int i = 0; i < endings.Length; i++)
            {
                string e = endings[i];
                if (!EndsIn(s, e, minStart)) continue;
                if (afterAJ)
                {
                    int start = s.Length - e.Length;
                    if (start < 1 || start - 1 < minStart || !IsAfterAJ(s[start - 1])) continue;
                }
                if (best == null || e.Length > best.Length) best = e;
            }
            return best;
        }

        private static bool EndsIn(string s, string suffix, int minStart)
        {
            if (s.Length < suffix.Length) return false;
            int start = s.Length - suffix.Length;
            if (start < minStart) return false;
            for (int i = 0; i < suffix.Length; i++)
                if (s[start + i] != suffix[i]) return false;
            return true;
        }

        private static string Strip(string s, string suffix)
        {
            return s.Substring(0, s.Length - suffix.Length);
        }

        /// <summary>Snowball tidy-up "undouble n": if the word ends with "nn", remove one n.</summary>
        private static string UndoubleN(string s, int rv)
        {
            int n = s.Length;
            if (n >= 2 && s[n - 1] == '\u043D' && s[n - 2] == '\u043D' && n - 1 >= rv)
                return s.Substring(0, n - 1);
            return s;
        }

        // ------------------------------------------------------------------
        //  English Porter stemmer (Porter 1980, steps 1a-5b)
        // ------------------------------------------------------------------
        private static bool IsPorterVowel(char c)
        {
            return c == 'a' || c == 'e' || c == 'i' || c == 'o' || c == 'u';
        }

        private static bool IsPorterConsonant(string w, int i)
        {
            char c = w[i];
            if (IsPorterVowel(c)) return false;
            if (c == 'y') return i == 0 ? true : !IsPorterConsonant(w, i - 1);
            return true;
        }

        /// <summary>Porter "measure": the number of VC sequences in the word.</summary>
        private static int Measure(string w)
        {
            int m = 0;
            int i = 0;
            int n = w.Length;
            while (i < n && IsPorterConsonant(w, i)) i++;
            while (i < n)
            {
                while (i < n && !IsPorterConsonant(w, i)) i++;
                if (i >= n) break;
                while (i < n && IsPorterConsonant(w, i)) i++;
                m++;
            }
            return m;
        }

        private static bool HasVowel(string w)
        {
            for (int i = 0; i < w.Length; i++)
                if (!IsPorterConsonant(w, i)) return true;
            return false;
        }

        /// <summary>Porter "*o": cvc where the final c is not w, x or y.</summary>
        private static bool EndsCvc(string w)
        {
            int n = w.Length;
            if (n < 3) return false;
            char last = w[n - 1];
            if (last == 'w' || last == 'x' || last == 'y') return false;
            return IsPorterConsonant(w, n - 3) && !IsPorterConsonant(w, n - 2) && IsPorterConsonant(w, n - 1);
        }

        private static bool EndsDoubleConsonant(string w)
        {
            int n = w.Length;
            if (n < 2) return false;
            char last = w[n - 1];
            if (last != w[n - 2]) return false;
            return IsPorterConsonant(w, n - 1);
        }

        /// <summary>Replace the longest matching suffix if the measure of the preceding stem is > 0.</summary>
        private static string PorterReplace(string w, string[] suffixes, string[] replacements)
        {
            int bestIndex = -1;
            for (int i = 0; i < suffixes.Length; i++)
            {
                if (!w.EndsWith(suffixes[i], StringComparison.Ordinal)) continue;
                if (bestIndex < 0 || suffixes[i].Length > suffixes[bestIndex].Length) bestIndex = i;
            }
            if (bestIndex < 0) return w;
            string stem = w.Substring(0, w.Length - suffixes[bestIndex].Length);
            if (Measure(stem) <= 0) return w;
            return stem + replacements[bestIndex];
        }

        private static readonly string[] Step2Suffixes = new string[]
        {
            "ational",
            "tional",
            "enci",
            "anci",
            "izer",
            "bli",
            "alli",
            "entli",
            "eli",
            "ousli",
            "ization",
            "ation",
            "ator",
            "alism",
            "iveness",
            "fulness",
            "ousness",
            "aliti",
            "iviti",
            "biliti",
            "logi"
        };

        private static readonly string[] Step2Replacements = new string[]
        {
            "ate",
            "tion",
            "ence",
            "ance",
            "ize",
            "ble",
            "al",
            "ent",
            "e",
            "ous",
            "ize",
            "ate",
            "ate",
            "al",
            "ive",
            "ful",
            "ous",
            "al",
            "ive",
            "ble",
            "log"
        };

        private static readonly string[] Step3Suffixes = new string[]
        {
            "icate",
            "ative",
            "alize",
            "iciti",
            "ical",
            "ful",
            "ness"
        };

        private static readonly string[] Step3Replacements = new string[]
        {
            "ic",
            "",
            "al",
            "ic",
            "ic",
            "",
            ""
        };

        private static readonly string[] Step4Suffixes = new string[]
        {
            "ement",
            "ance",
            "ence",
            "able",
            "ible",
            "ment",
            "ant",
            "ent",
            "al",
            "er",
            "ic",
            "ou",
            "ism",
            "ate",
            "iti",
            "ous",
            "ive",
            "ize"
        };

        /// <summary>The Porter (1980) English stemmer.  Input must already be normalized
        /// (lowercase ASCII letters); use <see cref="Stem"/> in production.</summary>
        public static string English(string word)
        {
            string w = Normalize(word);
            if (w.Length == 0) return w;

            // ---- step 1a ----
            if (w.EndsWith("sses", StringComparison.Ordinal)) w = w.Substring(0, w.Length - 2);
            else if (w.EndsWith("ies", StringComparison.Ordinal)) w = w.Substring(0, w.Length - 2);
            else if (w.EndsWith("ss", StringComparison.Ordinal)) { }
            else if (w.EndsWith("s", StringComparison.Ordinal)) w = w.Substring(0, w.Length - 1);

            // ---- step 1b ----
            bool step1bApplied = false;
            if (w.EndsWith("eed", StringComparison.Ordinal))
            {
                string stem = w.Substring(0, w.Length - 3);
                if (Measure(stem) > 0) w = stem + "ee";
            }
            else if (w.EndsWith("ed", StringComparison.Ordinal) && HasVowel(w.Substring(0, w.Length - 2)))
            {
                w = w.Substring(0, w.Length - 2);
                step1bApplied = true;
            }
            else if (w.EndsWith("ing", StringComparison.Ordinal) && HasVowel(w.Substring(0, w.Length - 3)))
            {
                w = w.Substring(0, w.Length - 3);
                step1bApplied = true;
            }
            if (step1bApplied)
            {
                if (w.EndsWith("at", StringComparison.Ordinal) || w.EndsWith("bl", StringComparison.Ordinal)
                    || w.EndsWith("iz", StringComparison.Ordinal))
                    w = w + "e";
                else if (EndsDoubleConsonant(w))
                {
                    char last = w[w.Length - 1];
                    if (last != 'l' && last != 's' && last != 'z') w = w.Substring(0, w.Length - 1);
                }
                else if (Measure(w) == 1 && EndsCvc(w)) w = w + "e";
            }

            // ---- step 1c ----
            if (w.EndsWith("y", StringComparison.Ordinal) && HasVowel(w.Substring(0, w.Length - 1)))
                w = w.Substring(0, w.Length - 1) + "i";

            // ---- steps 2 and 3 ----
            w = PorterReplace(w, Step2Suffixes, Step2Replacements);
            w = PorterReplace(w, Step3Suffixes, Step3Replacements);

            // ---- step 4: longest matching suffix with measure > 1 ----
            int bestIndex = -1;
            for (int i = 0; i < Step4Suffixes.Length; i++)
            {
                if (!w.EndsWith(Step4Suffixes[i], StringComparison.Ordinal)) continue;
                if (bestIndex < 0 || Step4Suffixes[i].Length > Step4Suffixes[bestIndex].Length) bestIndex = i;
            }
            if (bestIndex >= 0)
            {
                string stem = w.Substring(0, w.Length - Step4Suffixes[bestIndex].Length);
                if (Measure(stem) > 1) w = stem;
            }
            if (w.EndsWith("ion", StringComparison.Ordinal))
            {
                string stem = w.Substring(0, w.Length - 3);
                if (Measure(stem) > 1 && stem.Length > 0
                    && (stem[stem.Length - 1] == 's' || stem[stem.Length - 1] == 't'))
                    w = stem;
            }

            // ---- step 5a ----
            if (w.EndsWith("e", StringComparison.Ordinal))
            {
                string stem = w.Substring(0, w.Length - 1);
                int m = Measure(stem);
                if (m > 1 || (m == 1 && !EndsCvc(stem))) w = stem;
            }

            // ---- step 5b ----
            if (w.EndsWith("ll", StringComparison.Ordinal) && Measure(w) > 1) w = w.Substring(0, w.Length - 1);
            return w;
        }
    }
}
