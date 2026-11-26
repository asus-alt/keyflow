// Substitutions.cs -- text-expansion templates ("triggers") for KeyFlow (v0.12).
//
// Pure module: no Win32, no I/O, no state -- fully covered by --selftest.
//
// A rule is {Trigger, Replacement, Enabled}.  When a word is finished with a terminator
// (space/Enter/Tab/punctuation) KeyFlow looks for an enabled rule whose trigger matches the
// typed word; on a match the word in the document is replaced by the replacement template
// (Backspace x trigger length + SendUnicodeText).
//
// Templates may be multi-line ("line1\nline2") and may contain a CURSOR MARKER character
// (config substitutionMarker, default "|"): the marker is removed and the caret is moved
// back by the number of characters after it, so "Hello, |!" inserts "Hello, !" and leaves
// the caret between "," and "!".  Only the FIRST marker is meaningful.
//
// The Settings dialog edits the rules as one line per rule: "trigger = replacement".
// Replacement escapes: \n \r \t \\ ; a leading "!" marks a disabled rule, lines starting
// with '#' are comments.  config.json stores the rules as an array of objects, so the
// text format is only a UI convenience.
using System;
using System.Collections.Generic;
using System.Text;

namespace KeyFlow
{
    /// <summary>One substitution rule (config.json: substitutions[] element).</summary>
    public sealed class SubstitutionRule
    {
        public string Trigger;
        public string Replacement;
        public bool Enabled;

        public SubstitutionRule()
        {
            Trigger = "";
            Replacement = "";
            Enabled = true;
        }

        public SubstitutionRule(string trigger, string replacement, bool enabled)
        {
            Trigger = trigger == null ? "" : trigger;
            Replacement = replacement == null ? "" : replacement;
            Enabled = enabled;
        }

        public SubstitutionRule Clone()
        {
            return new SubstitutionRule(Trigger, Replacement, Enabled);
        }
    }

    /// <summary>What has to be typed for one rule: the final text plus the caret back-off.</summary>
    public sealed class SubstitutionResult
    {
        public string Text;
        public int CursorBack;
        public bool HasCursor;
    }

    public static class Substitutions
    {
        public const string DefaultMarker = "|";
        public const int MaxTriggerLength = 64;
        public const int MaxReplacementLength = 4096;
        public const int MaxRules = 1000;

        /// <summary>The marker is a single character; anything else falls back to "|".</summary>
        public static string NormalizeMarker(string marker)
        {
            if (string.IsNullOrEmpty(marker)) return DefaultMarker;
            return marker.Substring(0, 1);
        }

        /// <summary>Trim/dedupe/cap the rule list. The list instance is preserved (config live
        /// update contract, see Config.CleanWordList).</summary>
        public static List<SubstitutionRule> NormalizeRules(List<SubstitutionRule> rules)
        {
            List<SubstitutionRule> clean = new List<SubstitutionRule>();
            if (rules == null) return clean;
            for (int i = 0; i < rules.Count && clean.Count < MaxRules; i++)
            {
                SubstitutionRule rule = rules[i];
                if (rule == null) continue;
                string trigger = (rule.Trigger ?? "").Trim();
                if (trigger.Length == 0 || trigger.Length > MaxTriggerLength) continue;
                string replacement = rule.Replacement ?? "";
                if (replacement.Length > MaxReplacementLength) continue;
                bool duplicate = false;
                for (int j = 0; j < clean.Count; j++)
                {
                    if (string.Equals(clean[j].Trigger, trigger, StringComparison.Ordinal))
                    {
                        duplicate = true;
                        break;
                    }
                }
                if (duplicate) continue;
                clean.Add(new SubstitutionRule(trigger, replacement, rule.Enabled));
            }
            return clean;
        }

        /// <summary>First ENABLED rule that matches the typed word, or null. Exact
        /// (case-sensitive) matches win over case-insensitive ones; config order decides ties.</summary>
        public static SubstitutionRule FindMatch(List<SubstitutionRule> rules, string typed)
        {
            if (rules == null || rules.Count == 0 || string.IsNullOrEmpty(typed)) return null;
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < rules.Count; i++)
                {
                    SubstitutionRule rule = rules[i];
                    if (rule == null || !rule.Enabled) continue;
                    string trigger = rule.Trigger;
                    if (string.IsNullOrEmpty(trigger)) continue;
                    bool match = pass == 0
                        ? string.Equals(trigger, typed, StringComparison.Ordinal)
                        : string.Equals(trigger, typed, StringComparison.OrdinalIgnoreCase);
                    if (match) return rule;
                }
            }
            return null;
        }

        /// <summary>Split a replacement template into the text to be typed and the caret
        /// back-off (number of Left arrows to send after typing).</summary>
        public static SubstitutionResult Apply(SubstitutionRule rule, string marker)
        {
            SubstitutionResult result = new SubstitutionResult();
            string text = rule == null ? "" : (rule.Replacement ?? "");
            string m = NormalizeMarker(marker);
            int index = text.IndexOf(m, StringComparison.Ordinal);
            if (index < 0)
            {
                result.Text = text;
                result.CursorBack = 0;
                result.HasCursor = false;
                return result;
            }
            result.Text = text.Remove(index, 1);
            result.CursorBack = result.Text.Length - index;
            if (result.CursorBack < 0) result.CursorBack = 0;
            result.HasCursor = true;
            return result;
        }

        /// <summary>Parse the Settings "trigger = replacement" text (one rule per line).</summary>
        public static List<SubstitutionRule> ParseLines(string text)
        {
            List<SubstitutionRule> rules = new List<SubstitutionRule>();
            if (string.IsNullOrEmpty(text)) return rules;
            string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (int i = 0; i < lines.Length && rules.Count < MaxRules; i++)
            {
                string line = (lines[i] ?? "").Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                bool enabled = true;
                if (line[0] == '!')
                {
                    enabled = false;
                    line = line.Substring(1).TrimStart();
                }
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string trigger = line.Substring(0, eq).Trim();
                if (trigger.Length == 0) continue;
                string replacement = Unescape(line.Substring(eq + 1).Trim());
                rules.Add(new SubstitutionRule(trigger, replacement, enabled));
            }
            return rules;
        }

        /// <summary>Format the rules back to the Settings text format.</summary>
        public static string FormatLines(List<SubstitutionRule> rules)
        {
            StringBuilder sb = new StringBuilder();
            if (rules == null) return "";
            for (int i = 0; i < rules.Count; i++)
            {
                SubstitutionRule rule = rules[i];
                if (rule == null) continue;
                if (sb.Length > 0) sb.Append("\r\n");
                if (!rule.Enabled) sb.Append("! ");
                sb.Append(rule.Trigger);
                sb.Append(" = ");
                sb.Append(Escape(rule.Replacement ?? ""));
            }
            return sb.ToString();
        }

        private static string Escape(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            StringBuilder sb = new StringBuilder(text.Length + 8);
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == '\\') sb.Append("\\\\");
                else if (ch == '\r') { if (i + 1 < text.Length && text[i + 1] == '\n') i++; sb.Append("\\n"); }
                else if (ch == '\n') sb.Append("\\n");
                else if (ch == '\t') sb.Append("\\t");
                else sb.Append(ch);
            }
            return sb.ToString();
        }

        private static string Unescape(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            StringBuilder sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch != '\\' || i + 1 >= text.Length)
                {
                    sb.Append(ch);
                    continue;
                }
                char next = text[i + 1];
                i++;
                if (next == 'n') sb.Append('\n');
                else if (next == 'r') sb.Append('\r');
                else if (next == 't') sb.Append('\t');
                else if (next == '\\') sb.Append('\\');
                else sb.Append(next);
            }
            return sb.ToString();
        }
    }
}
