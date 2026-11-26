// Detector.cs -- the "typed in wrong layout?" decision engine.
//
// Formula (identical to tools/model/eval_proto.py):
//   score(text, L)  = sum over letter-runs r of
//                        log10(P_word_L(r))                if r is in L's word dictionary
//                        log10(P_ngram_L(r)) + oovPenalty  otherwise
//   diff = score(typed, activeLayout) - score(converted, otherLayout)
//   convert  <=>  letters >= AutoMinLetters  &&  diff < -threshold[lettersBucket]
//
// v0.8 rules, checked BEFORE the statistical thresholds:
//   * userWords / learnedWords (lowercase+trim): typed is listed -> keep ("user-word");
//     converted is listed and typed is not -> convert ("user-word-target");
//     v0.11: matching is by STEM as well as exactly (src/Stemmer.cs, src/WordDictionary.cs),
//     so one added word protects all of its forms; single letters and digits stay exact.
//   * short words (letters <= 3) are conservative: convert only on dictionary evidence
//     (typed OOV in its layout AND converted a known word in the other layout,
//     "short-word-convert"); keep when the opposite holds ("short-word-keep").
//     When both forms are known/unknown the statistical thresholds still decide, so
//     the measured corpus metrics do not regress.  Dictionary lookup is lowercase and
//     treats U+0451 (yo) as U+0435 (ye): the 30k word lists often store only the
//     plain "ye" spelling.
using System;
using System.Collections.Generic;

namespace KeyFlow
{
    public sealed class DetectorOptions
    {
        public int AutoMinLetters;
        public double[] Thresholds;
        public double OovPenalty;
        public bool UseWordDictionary;
        /// <summary>v0.8: user words; the LIST INSTANCE is shared with AppConfig so learning is live.</summary>
        public List<string> UserWords;
        /// <summary>v0.8: automatically learned words; shared with AppConfig.</summary>
        public List<string> LearnedWords;

        public DetectorOptions()
        {
            AutoMinLetters = 1;
            Thresholds = new double[] { 0.0, 1.0, 2.12, 2.0, 0.0, 0.0 };
            OovPenalty = -1.0;
            UseWordDictionary = true;
            UserWords = new List<string>();
            LearnedWords = new List<string>();
        }

        public static DetectorOptions FromConfig(AppConfig config)
        {
            DetectorOptions o = new DetectorOptions();
            if (config == null) return o;
            o.AutoMinLetters = config.AutoMinLetters;
            o.Thresholds = (double[])config.Thresholds.Clone();
            o.OovPenalty = config.OovPenalty;
            o.UseWordDictionary = config.UseWordDictionary;
            o.UserWords = config.UserWords;
            o.LearnedWords = config.LearnedWords;
            return o;
        }
    }

    public sealed class Decision
    {
        public bool Convert;
        public string Typed;
        public string Converted;
        public string Layout;
        public string TargetLayout;
        public double ScoreTyped;
        public double ScoreOther;
        public double Diff;
        public int Letters;
        public string Reason;
    }

    public sealed class Detector
    {
        /// <summary>A single letter is a real word of the language only if log10 P(word) is above this.
        /// Real RU single-letter words: я, в, и, с, у, а, о, к, п. Real EN ones: i, a.
        /// Everything below is noise from the frequency list (letters counted in subtitles).</summary>
        public const double SingleLetterWordLog10 = -3.0;
        /// <summary>v0.8: "short word" buckets use dictionary evidence before thresholds.</summary>
        public const int ShortWordMaxLetters = 3;

        private readonly ModelSet _models;
        private readonly DetectorOptions _opts;

        public Detector(ModelSet models, DetectorOptions opts)
        {
            if (models == null) throw new ArgumentNullException("models");
            _models = models;
            _opts = opts ?? new DetectorOptions();
        }

        public DetectorOptions Options { get { return _opts; } }

        /// <summary>Re-point the shared user/learned word lists after the config was replaced
        /// (settings dialog / config reload / a newly learned word) and warm the stem cache
        /// for the whole dictionary (v0.11).</summary>
        public void SyncFromConfig(AppConfig config)
        {
            if (config == null) return;
            _opts.UserWords = config.UserWords;
            _opts.LearnedWords = config.LearnedWords;
            WordDictionary.SyncFromConfig(config);
        }

        public static int Bucket(int letters)
        {
            if (letters <= 2) return 0;
            if (letters <= 3) return 1;
            if (letters <= 4) return 2;
            if (letters <= 5) return 3;
            if (letters <= 6) return 4;
            return 5;
        }

        public static double ThresholdFor(double[] thresholds, int letters)
        {
            int b = Bucket(letters);
            if (thresholds == null) return 0.0;
            if (b >= thresholds.Length) b = thresholds.Length - 1;
            return thresholds[b];
        }

        public double Score(string text, string layout)
        {
            LangModel m = _models.Get(layout);
            if (m == null) return 0.0;
            List<string> runs = LayoutMap.LetterRuns(text, layout);
            double total = 0.0;
            for (int i = 0; i < runs.Count; i++)
                total += m.ScoreRun(runs[i], _opts.UseWordDictionary, _opts.OovPenalty);
            return total;
        }

        public Decision Decide(string typed, string layout)
        {
            Decision d = new Decision();
            d.Typed = typed;
            d.Layout = layout;
            if (typed == null || typed.Length == 0) { d.Reason = "empty"; return d; }
            if (layout != LayoutMap.En && layout != LayoutMap.Ru)
            {
                d.Reason = "auto-unsupported-layout:" + layout;
                return d;
            }
            string other = LayoutMap.Other(layout);
            d.TargetLayout = other;
            d.Letters = LayoutMap.LetterCount(typed, layout);
            d.Converted = LayoutMap.Convert(typed, layout, other);
            if (d.Letters == 0) { d.Reason = "no-letters"; return d; }
            if (d.Converted == typed) { d.Reason = "identity"; return d; }

            d.ScoreTyped = Score(typed, layout);
            d.ScoreOther = Score(d.Converted, other);
            d.Diff = d.ScoreTyped - d.ScoreOther;

            // ---- v0.8: explicit user dictionary wins over the statistics ----
            //   typed is a user/learned word      -> keep ("user-word")
            //   converted is a user/learned word  -> convert ("user-word-target")
            if (InUserDictionary(typed))
            {
                d.Reason = "user-word";
                return d;
            }
            if (InUserDictionary(d.Converted))
            {
                d.Convert = true;
                d.Reason = "user-word-target";
                return d;
            }

            if (d.Letters < _opts.AutoMinLetters) { d.Reason = "below-min-letters"; return d; }

            // ---- v0.10: a single letter needs strong statistical evidence ----
            // One character carries almost no context, so the normal thresholds are useless.
            // A single letter is converted only when the other layout's letter is MUCH more
            // likely (>= SingleLetterMargin orders of magnitude): EN "b" -> RU "и" converts,
            // while "a", "i", "s", "я", "в" and similar stay put.
            if (d.Letters == 1)
            {
                // Only a pure single letter ("b") may convert. Tokens like "C++", "v[", "a1"
                // mix a letter with symbols (code, URLs, emoticons) and must never be touched.
                if (typed.Length > 1)
                {
                    d.Reason = "single-letter-keep";
                    return d;
                }
                // Convert when the typed letter is NOT a real word of its own language and the
                // other layout's letter IS a real (frequent) word: EN "f" -> RU "а" converts,
                // while "a"/"i" (real EN words) and RU "я"/"в"/"и" stay put.
                bool typedIsWord = IsCommonSingleLetter(typed, layout);
                bool convertedIsWord = IsCommonSingleLetter(d.Converted, other);
                if (!typedIsWord && convertedIsWord)
                {
                    d.Convert = true;
                    d.Reason = "single-letter-convert";
                }
                else
                {
                    d.Reason = "single-letter-keep";
                }
                return d;
            }

            // ---- v0.8: short words (2-3 letters) are conservative ----
            // Only dictionary evidence can force a decision here; when both forms are
            // known (or both unknown) the calibrated statistical thresholds below still
            // decide, which keeps the measured corpus metrics from regressing.
            if (d.Letters <= ShortWordMaxLetters && _opts.UseWordDictionary)
            {
                bool typedKnown = IsKnownWord(typed, layout);
                bool convertedKnown = IsKnownWord(d.Converted, other);
                if (!typedKnown && convertedKnown)
                {
                    d.Convert = true;
                    d.Reason = "short-word-convert";
                    return d;
                }
                if (typedKnown && !convertedKnown)
                {
                    d.Convert = false;
                    d.Reason = "short-word-keep";
                    return d;
                }
            }

            double thr = ThresholdFor(_opts.Thresholds, d.Letters);
            if (d.Diff < -thr)
            {
                d.Convert = true;
                d.Reason = "confident";
            }
            else
            {
                d.Reason = "not-confident";
            }
            return d;
        }

        /// <summary>True when a single letter is a real, frequent word of the language.</summary>
        private bool IsCommonSingleLetter(string letter, string layout)
        {
            LangModel m = _models.Get(layout);
            if (m == null || m.WordLog10 == null || string.IsNullOrEmpty(letter)) return false;
            string key = letter.ToLowerInvariant().Replace('\u0451', '\u0435');
            double lp;
            if (!m.WordLog10.TryGetValue(key, out lp)) return false;
            return lp > SingleLetterWordLog10;
        }

        /// <summary>True when text (or its word key) is in userWords or learnedWords, by exact
        /// match or by stem (v0.11 word forms).</summary>
        private bool InUserDictionary(string text)
        {
            return WordDictionary.ContainsStem(_opts.UserWords, text)
                || WordDictionary.ContainsStem(_opts.LearnedWords, text);
        }

        /// <summary>v0.8 short-word dictionary test: every letter run of the text must be a
        /// word of <paramref name="layout"/>. Lookup is lowercase; U+0451 is folded to U+0435.
        /// v0.11: also used by the stuck-Shift normalization (StuckShift.Suggest).</summary>
        public bool IsKnownWord(string text, string layout)
        {
            LangModel m = _models.Get(layout);
            if (m == null || m.WordLog10 == null || m.WordLog10.Count == 0) return false;
            List<string> runs = LayoutMap.LetterRuns(text, layout);
            if (runs.Count == 0) return false;
            for (int i = 0; i < runs.Count; i++)
            {
                string word = runs[i].ToLowerInvariant().Replace('\u0451', '\u0435');
                if (!m.WordLog10.ContainsKey(word)) return false;
            }
            return true;
        }

        /// <summary>Force-convert on explicit user request (hotkey), independent of thresholds.</summary>
        public Decision DecideForce(string typed, string layout)
        {
            Decision d = Decide(typed, layout);
            if (layout == LayoutMap.En || layout == LayoutMap.Ru || layout == LayoutMap.Uk)
            {
                string other = LayoutMap.Other(layout);
                d.TargetLayout = other;
                d.Converted = LayoutMap.Convert(typed, layout, other);
                d.Letters = LayoutMap.LetterCount(typed, layout);
                d.Convert = true;
                d.Reason = "user-requested";
            }
            return d;
        }
    }
}
