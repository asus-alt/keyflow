// CorrectionEngine.cs -- v0.15: the rule chain that decides what to do with the word
// that has just been terminated.  Extracted from KeyboardPipeline (EvaluateAndMaybeCorrect)
// so the decision logic is separate from the hook/buffer/toggle mechanics:
//
//   pin (manual toggle) -> substitutions -> domain suffix (v0.14/0.15) -> detector
//   (with the stuck-Shift case fix applied to the detector input: it always runs before
//   the layout decision, so one retype carries both the fixed case and the conversion).
//
// Plan() is pure decision-making: it never sends input, never edits the buffer and never
// updates counters.  It returns a CorrectionPlan that KeyboardPipeline executes and records.
// Monitor-mode and skip log lines are written here (they describe the decision itself).
using System;

namespace KeyFlow
{
    /// <summary>All inputs of one evaluation (built by KeyboardPipeline).</summary>
    public sealed class CorrectionRequest
    {
        public string Layout;
        public string BufferText;
        public string Lead = "";
        public string LeadLayout;
        public char Punctuation;
        public bool HasPunctuation;
        public string Separator;
        public IntPtr Hwnd;
        public string ProcessName;
        public long NowMs;
        public bool WordAfterDot;
        public bool PrevLatin;
        public bool PinValid;
        public string PinText;
        public string PinLayout;
        public IntPtr PinHwnd;
        public long PinMs;
        public bool Active;
        public bool LogDecisions;
        // v0.15.4: per-character Shift/CapsLock modifier bits (LayoutMap.Mod).
        // Mods aligns with BufferText; LeadMods aligns with Lead.
        public byte[] Mods;
        public byte[] LeadMods;
        public byte PunctuationMod;
    }

    public enum CorrectionAction
    {
        /// <summary>Keep the text as typed (also the action in monitor mode).</summary>
        Keep,
        /// <summary>Replace the lead + buffer with the converted text.</summary>
        Convert,
        /// <summary>Stuck Shift only: reprint the word with the fixed case, same layout.</summary>
        CaseFix,
        /// <summary>An explicit substitution template matched the raw buffer.</summary>
        Substitute,
        /// <summary>The text was pinned by a manual double-Shift toggle: skip auto-conversion.</summary>
        Pinned
    }

    /// <summary>What the pipeline has to execute and remember.</summary>
    public sealed class CorrectionPlan
    {
        public CorrectionAction Action;
        public Decision Decision;
        /// <summary>Detector input: case-fixed buffer plus the punctuation (if any).</summary>
        public string Typed;
        public string BufferText;
        public string CaseFixed;
        public string CaseInfo;
        public string BaseInfo;
        public string Lead = "";
        public string LeadLayout;
        public string LeadConverted;
        /// <summary>The text that is in the document after the action.</summary>
        public string FinalText;
        public string FinalLayout;
        public bool AutoConverted;
        public bool SuppressPunctuation;
        public bool LeadIncluded;
        // v0.15.4: key modifier bits aligned with FinalText and with the separately
        // recorded lead (when the lead was not folded into FinalText).
        public byte[] FinalMods;
        public byte[] RecordLeadMods;
        public int Backspaces;
        public bool PinMatched;
        public bool DomainRuleHit;
        // substitution
        public string SubstituteText;
        public int SubstituteCursorBack;
        public string SubstituteInfo;
    }

    public sealed class CorrectionEngine
    {
        private readonly AppConfig _config;
        private readonly Detector _detector;

        public CorrectionEngine(AppConfig config, Detector detector)
        {
            if (config == null) throw new ArgumentNullException("config");
            if (detector == null) throw new ArgumentNullException("detector");
            _config = config;
            _detector = detector;
        }

        public AppConfig Config { get { return _config; } }
        public Detector Detector { get { return _detector; } }

        public CorrectionPlan Plan(CorrectionRequest r)
        {
            if (r == null) throw new ArgumentNullException("r");
            CorrectionPlan p = new CorrectionPlan();
            string bufferText = r.BufferText ?? "";
            string layout = r.Layout;
            string lead = r.Lead ?? "";
            p.BufferText = bufferText;
            p.Lead = lead;
            p.LeadLayout = r.LeadLayout;
            p.FinalText = bufferText;
            p.FinalLayout = layout;

            // v0.15.4: key modifiers.  A key that prints punctuation in the current
            // layout but a letter in the other layout (e.g. EN ';' -> RU \u0436) has no
            // case of its own in the buffer; remember Shift/CapsLock for every key so the
            // converted letter gets the case the user actually typed and toggles back to
            // the same punctuation.
            byte[] wordMods = LayoutMap.NormalizeMods(bufferText, r.Mods);
            byte[] leadMods = LayoutMap.NormalizeMods(lead, r.LeadMods);
            byte[] rawMods = r.HasPunctuation ? LayoutMap.AppendMod(wordMods, r.PunctuationMod) : wordMods;
            p.FinalMods = rawMods;
            p.RecordLeadMods = leadMods;

            // ---- v0.11: stuck Shift ("SLovo" -> "Slovo"), ALWAYS before the layout decision.
            // The case fix is decided against the CURRENT layout's 30k dictionary (the word is
            // not reprinted blindly); the layout conversion below then converts the already
            // case-fixed text, so one retype can carry both changes.
            string caseFixed = null;
            if (_config.FixStuckShift && bufferText.Length > 0)
                caseFixed = StuckShift.Suggest(bufferText, layout, _detector.IsKnownWord);
            string typedCore = caseFixed != null ? caseFixed : bufferText;
            string typed = r.HasPunctuation ? typedCore + r.Punctuation : typedCore;
            byte[] typedMods = LayoutMap.NormalizeMods(typedCore, wordMods);
            if (r.HasPunctuation) typedMods = LayoutMap.AppendMod(typedMods, r.PunctuationMod);
            // What is actually in the document if no retype is performed.  `typed` is the
            // detector's hypothetical input after a possible stuck-Shift fix; it must not
            // be recorded as the document text when that fix is not applied (monitor mode,
            // too-long word, pinned text).
            string rawTyped = r.HasPunctuation ? bufferText + r.Punctuation : bufferText;
            p.CaseFixed = caseFixed;
            p.Typed = typed;
            p.CaseInfo = caseFixed == null ? "" : " case-fixed=" + Quote(bufferText) + "->" + Quote(caseFixed);

            // ---- v0.11: pinned-by-user. A manual double-Shift toggle pins its result for 10 s;
            // the very next terminator that evaluates exactly the toggled text in the same window
            // must NOT auto-convert it again. One-shot: any terminator consumes the pin (the
            // pipeline clears its pin state after Plan() returns).
            if (r.PinValid)
            {
                long pinAge = r.NowMs - r.PinMs;
                bool pinned = r.Hwnd == r.PinHwnd && pinAge >= 0 && pinAge <= KeyboardPipeline.PinLifetimeMs
                              && string.Equals(bufferText, r.PinText, StringComparison.Ordinal);
                if (pinned)
                {
                    p.PinMatched = true;
                    p.Action = CorrectionAction.Pinned;
                    p.FinalText = rawTyped;
                    p.FinalLayout = layout;
                    if (r.LogDecisions)
                        Logger.Write("auto-conversion skipped: the word was toggled manually (pinned-by-user)"
                                     + " typed=" + Quote(typed) + " layout=" + layout);
                    return p;
                }
            }

            string proc = r.ProcessName;

            // ---- v0.12: substitutions (text expansion) come BEFORE everything else: an explicit
            // user template wins over the stuck-Shift fix and the statistical layout decision.
            // The trigger is matched against the RAW typed buffer, so the case fix cannot change
            // what the user typed. The terminator keystroke is not consumed.
            if (_config.SubstitutionsEnabled && bufferText.Length > 0)
            {
                SubstitutionRule substituteRule = Substitutions.FindMatch(_config.SubstitutionRules, bufferText);
                if (substituteRule != null)
                {
                    SubstitutionResult substitute = Substitutions.Apply(substituteRule, _config.SubstitutionMarker);
                    p.Action = CorrectionAction.Substitute;
                    p.SubstituteText = substitute.Text;
                    p.SubstituteCursorBack = substitute.CursorBack;
                    p.SubstituteInfo = "app=" + (proc == null ? "?" : proc)
                                        + " layout=" + layout + " typed=" + Quote(bufferText)
                                        + " trigger=" + Quote(substituteRule.Trigger)
                                        + " replacement=" + Quote(substitute.Text)
                                        + " cursorBack=" + substitute.CursorBack;
                    if (!r.Active)
                    {
                        // Monitor mode applies nothing and lets the punctuation key through;
                        // model the actual document text, just as the Keep branch does.
                        p.FinalText = rawTyped;
                        if (r.LogDecisions)
                            Logger.Write("monitor " + p.SubstituteInfo + " action=would-substitute");
                    }
                    return p;
                }
            }

            // ---- v0.14/0.15: domain suffix after a dot ("reg.ru" stays "reg.ru", not "reg.\u043a\u0433").
            // If the token is already a TLD -> keep; if the OTHER layout gives a real TLD AND the
            // word before the dot was a Latin host label -> convert. Everything else goes to the
            // detector ("\u0434\u0430.\u043d\u0435" typed in RU must never become "\u0434\u0430.yt").
            Decision d = null;
            if (r.WordAfterDot && DomainSuffix.LooksLikeSuffix(bufferText))
            {
                string domainLower = bufferText.ToLowerInvariant();
                string domainOther = LayoutMap.Other(layout);
                string domainConverted = LayoutMap.ConvertWithModifiers(bufferText, layout, domainOther, wordMods);
                if (DomainSuffix.IsTld(domainLower))
                {
                    d = new Decision();
                    d.Convert = false;
                    d.Typed = typed;
                    d.Converted = domainConverted;
                    d.Layout = layout;
                    d.TargetLayout = domainOther;
                    d.Diff = 0;
                    d.Letters = LayoutMap.LetterCount(typed, layout);
                    d.Reason = "domain-tld";
                }
                else if (r.PrevLatin
                         && !string.Equals(domainConverted, bufferText, StringComparison.Ordinal)
                         && DomainSuffix.IsTld(domainConverted.ToLowerInvariant()))
                {
                    d = new Decision();
                    d.Convert = true;
                    d.Typed = typed;
                    d.Converted = domainConverted;
                    d.Layout = layout;
                    d.TargetLayout = domainOther;
                    d.Diff = 0;
                    d.Letters = LayoutMap.LetterCount(typed, layout);
                    d.Reason = "domain-tld-convert";
                }
                if (d != null) p.DomainRuleHit = true;
            }
            // v0.15.3: a leading punctuation key (',' -> RU \u0431, ';' -> \u0436, '[' -> \u0445)
            // is the first letter of a word typed in the wrong layout.  The buffer-only
            // detector cannot see that letter (e.g. "snm" = "\u044b\u0442\u044c" is already
            // converted, but "\u0431\u044b\u043b" = ",sk" needs the leading comma to be
            // recognized).  If the buffer alone says KEEP, retry the decision with the
            // recent leading punctuation included.  A buffer that already converts keeps
            // its old decision (the '>' -> \u044e case), so this only rescues clear misses.
            bool leadInDetector = false;
            if (d == null)
            {
                d = _detector.Decide(typed, layout);
                if (!d.Convert && lead.Length > 0
                    && string.Equals(r.LeadLayout, layout, StringComparison.Ordinal))
                {
                    Decision withLead = _detector.Decide(lead + typed, layout);
                    if (withLead.Convert)
                    {
                        d = withLead;
                        leadInDetector = true;
                    }
                }
            }
            // Re-apply the exact key modifiers to the detached detector's converted
            // text.  The statistical decision itself is case-insensitive; only the
            // printed result needs the case/shifted punctuation that the typing keys imply.
            if (!p.DomainRuleHit && d != null && d.TargetLayout != null && d.TargetLayout != LayoutMap.Unknown)
            {
                if (leadInDetector)
                    d.Converted = LayoutMap.ConvertWithModifiers(lead + typed, layout, d.TargetLayout,
                                                                  LayoutMap.ConcatMods(leadMods, typedMods));
                else
                    d.Converted = LayoutMap.ConvertWithModifiers(typed, layout, d.TargetLayout, typedMods);
            }
            p.Decision = d;
            p.BaseInfo = "app=" + (proc == null ? "?" : proc) + " layout=" + layout
                         + " typed=" + Quote(typed) + " diff=" + d.Diff.ToString("0.00")
                         + " letters=" + d.Letters + " reason=" + d.Reason + p.CaseInfo;
            // Until the Convert/CaseFix branches below say otherwise, the document still
            // contains the raw user input (not the hypothetical case-fixed detector input).
            p.FinalText = rawTyped;
            p.FinalLayout = layout;

            if (!r.Active)
            {
                if (r.LogDecisions)
                    Logger.Write("monitor " + p.BaseInfo + " action=" + (d.Convert ? "would-convert -> " + Quote(d.Converted) : "keep"));
                return p;
            }

            if (!d.Convert)
            {
                // v0.11: stuck Shift only -- the layout stays, only the case is reprinted.
                if (caseFixed != null && bufferText.Length <= _config.MaxAutoRetypeLength)
                {
                    p.Action = CorrectionAction.CaseFix;
                    // FinalText describes the document AFTER the original punctuation key
                    // reaches the application; the retype itself uses p.CaseFixed only.
                    p.FinalText = r.HasPunctuation ? caseFixed + r.Punctuation : caseFixed;
                    byte[] caseMods = LayoutMap.NormalizeMods(caseFixed, wordMods);
                    if (r.HasPunctuation) caseMods = LayoutMap.AppendMod(caseMods, r.PunctuationMod);
                    p.FinalMods = caseMods;
                }
                else if (r.LogDecisions)
                {
                    Logger.Write("active " + p.BaseInfo + " action=keep");
                }
                return p;
            }

            if (lead.Length + typed.Length > _config.MaxAutoRetypeLength)
            {
                if (r.LogDecisions)
                    Logger.Write("active " + p.BaseInfo + " action=skip-too-long (" + typed.Length + " > " + _config.MaxAutoRetypeLength + ")");
                return p;
            }

            // The application currently holds [leading punctuation +] bufferText (the punctuation
            // keystroke has not reached it yet). Replace that whole prefix with the converted
            // text: a leading symbol may itself be a shifted letter of the other layout, so it
            // must be converted too.
            string leadConverted = lead.Length == 0 ? ""
                                 : LayoutMap.ConvertWithModifiers(lead, r.LeadLayout ?? layout, d.TargetLayout, leadMods);
            p.Action = CorrectionAction.Convert;
            p.LeadConverted = leadConverted;
            p.Backspaces = lead.Length + bufferText.Length;
            p.AutoConverted = true;
            p.SuppressPunctuation = r.HasPunctuation;
            p.LeadIncluded = lead.Length > 0;
            // With the lead included in the detector input, d.Converted already contains
            // the converted lead.  Otherwise it still has to be prepended explicitly.
            p.FinalText = leadInDetector ? d.Converted : leadConverted + d.Converted;
            p.FinalLayout = d.TargetLayout;
            p.FinalMods = LayoutMap.ConcatMods(leadMods, typedMods);
            p.RecordLeadMods = null;
            return p;
        }

        private static string Quote(string s)
        {
            return "\"" + (s == null ? "" : s) + "\"";
        }
    }
}
