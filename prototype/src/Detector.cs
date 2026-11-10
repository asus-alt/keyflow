// Detector.cs -- the "typed in wrong layout?" decision engine.
//
// Formula (identical to tools/model/eval_proto.py):
//   score(text, L)  = sum over letter-runs r of
//                        log10(P_word_L(r))                if r is in L's word dictionary
//                        log10(P_ngram_L(r)) + oovPenalty  otherwise
//   diff = score(typed, activeLayout) - score(converted, otherLayout)
//   convert  <=>  letters >= AutoMinLetters  &&  diff < -threshold[lettersBucket]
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

        public DetectorOptions()
        {
            AutoMinLetters = 2;
            Thresholds = new double[] { 0.0, 1.0, 2.12, 2.0, 0.0, 0.0 };
            OovPenalty = -1.0;
            UseWordDictionary = true;
        }

        public static DetectorOptions FromConfig(AppConfig config)
        {
            DetectorOptions o = new DetectorOptions();
            if (config == null) return o;
            o.AutoMinLetters = config.AutoMinLetters;
            o.Thresholds = (double[])config.Thresholds.Clone();
            o.OovPenalty = config.OovPenalty;
            o.UseWordDictionary = config.UseWordDictionary;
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
        private readonly ModelSet _models;
        private readonly DetectorOptions _opts;

        public Detector(ModelSet models, DetectorOptions opts)
        {
            if (models == null) throw new ArgumentNullException("models");
            _models = models;
            _opts = opts ?? new DetectorOptions();
        }

        public DetectorOptions Options { get { return _opts; } }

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

            if (d.Letters < _opts.AutoMinLetters) { d.Reason = "below-min-letters"; return d; }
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
