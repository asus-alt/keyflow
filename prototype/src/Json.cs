// Json.cs -- tiny dependency-free JSON reader/writer (config and diagnostics only).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace KeyFlow
{
    public static class Json
    {
        // ---------------- parsing ----------------
        public static object Parse(string text)
        {
            if (text == null) throw new FormatException("null JSON");
            int pos = 0;
            object v = ParseValue(text, ref pos);
            SkipWs(text, ref pos);
            if (pos != text.Length) throw new FormatException("trailing JSON at offset " + pos);
            return v;
        }

        private static void SkipWs(string s, ref int pos)
        {
            while (pos < s.Length)
            {
                char c = s[pos];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n') pos++;
                else break;
            }
        }

        private static object ParseValue(string s, ref int pos)
        {
            SkipWs(s, ref pos);
            if (pos >= s.Length) throw new FormatException("unexpected end of JSON");
            char c = s[pos];
            if (c == '{') return ParseObject(s, ref pos);
            if (c == '[') return ParseArray(s, ref pos);
            if (c == '"') return ParseString(s, ref pos);
            if (c == 't' || c == 'f')
            {
                if (Match(s, ref pos, "true")) return true;
                if (Match(s, ref pos, "false")) return false;
                throw new FormatException("bad literal at " + pos);
            }
            if (c == 'n')
            {
                if (Match(s, ref pos, "null")) return null;
                throw new FormatException("bad literal at " + pos);
            }
            return ParseNumber(s, ref pos);
        }

        private static bool Match(string s, ref int pos, string lit)
        {
            if (pos + lit.Length > s.Length) return false;
            if (string.CompareOrdinal(s, pos, lit, 0, lit.Length) != 0) return false;
            pos += lit.Length;
            return true;
        }

        private static Dictionary<string, object> ParseObject(string s, ref int pos)
        {
            Dictionary<string, object> obj = new Dictionary<string, object>(StringComparer.Ordinal);
            pos++; // {
            SkipWs(s, ref pos);
            if (pos < s.Length && s[pos] == '}') { pos++; return obj; }
            while (true)
            {
                SkipWs(s, ref pos);
                if (pos >= s.Length || s[pos] != '"') throw new FormatException("expected key at " + pos);
                string key = ParseString(s, ref pos);
                SkipWs(s, ref pos);
                if (pos >= s.Length || s[pos] != ':') throw new FormatException("expected ':' at " + pos);
                pos++;
                obj[key] = ParseValue(s, ref pos);
                SkipWs(s, ref pos);
                if (pos >= s.Length) throw new FormatException("unterminated object");
                if (s[pos] == ',') { pos++; continue; }
                if (s[pos] == '}') { pos++; return obj; }
                throw new FormatException("expected ',' or '}' at " + pos);
            }
        }

        private static List<object> ParseArray(string s, ref int pos)
        {
            List<object> arr = new List<object>();
            pos++; // [
            SkipWs(s, ref pos);
            if (pos < s.Length && s[pos] == ']') { pos++; return arr; }
            while (true)
            {
                arr.Add(ParseValue(s, ref pos));
                SkipWs(s, ref pos);
                if (pos >= s.Length) throw new FormatException("unterminated array");
                if (s[pos] == ',') { pos++; continue; }
                if (s[pos] == ']') { pos++; return arr; }
                throw new FormatException("expected ',' or ']' at " + pos);
            }
        }

        private static string ParseString(string s, ref int pos)
        {
            pos++; // opening quote
            StringBuilder sb = new StringBuilder();
            while (true)
            {
                if (pos >= s.Length) throw new FormatException("unterminated string");
                char c = s[pos++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                if (pos >= s.Length) throw new FormatException("unterminated escape");
                char e = s[pos++];
                if (e == '"' || e == '\\' || e == '/') sb.Append(e);
                else if (e == 'b') sb.Append('\b');
                else if (e == 'f') sb.Append('\f');
                else if (e == 'n') sb.Append('\n');
                else if (e == 'r') sb.Append('\r');
                else if (e == 't') sb.Append('\t');
                else if (e == 'u')
                {
                    if (pos + 4 > s.Length) throw new FormatException("bad \\u escape");
                    sb.Append((char)int.Parse(s.Substring(pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                    pos += 4;
                }
                else throw new FormatException("bad escape \\" + e);
            }
        }

        private static double ParseNumber(string s, ref int pos)
        {
            int start = pos;
            if (pos < s.Length && (s[pos] == '-' || s[pos] == '+')) pos++;
            while (pos < s.Length)
            {
                char c = s[pos];
                if ((c >= '0' && c <= '9') || c == '.' || c == 'e' || c == 'E' || c == '+' || c == '-') pos++;
                else break;
            }
            if (pos == start) throw new FormatException("expected number at " + start);
            return double.Parse(s.Substring(start, pos - start), CultureInfo.InvariantCulture);
        }

        // ---------------- writing ----------------
        public static string Serialize(object value)
        {
            StringBuilder sb = new StringBuilder();
            WriteValue(sb, value, 0, false);
            return sb.ToString();
        }

        public static string SerializePretty(object value)
        {
            StringBuilder sb = new StringBuilder();
            WriteValue(sb, value, 0, true);
            return sb.ToString();
        }

        private static void WriteValue(StringBuilder sb, object value, int indent, bool pretty)
        {
            if (value == null) { sb.Append("null"); return; }
            if (value is string) { WriteString(sb, (string)value); return; }
            if (value is bool) { sb.Append(((bool)value) ? "true" : "false"); return; }
            if (value is double) { sb.Append(FormatDouble((double)value)); return; }
            if (value is float) { sb.Append(FormatDouble((float)value)); return; }
            if (value is int) { sb.Append(((int)value).ToString(CultureInfo.InvariantCulture)); return; }
            if (value is long) { sb.Append(((long)value).ToString(CultureInfo.InvariantCulture)); return; }
            Dictionary<string, object> obj = value as Dictionary<string, object>;
            if (obj != null) { WriteObject(sb, obj, indent, pretty); return; }
            List<object> arr = value as List<object>;
            if (arr != null) { WriteArray(sb, arr, indent, pretty); return; }
            throw new ArgumentException("unsupported JSON value type: " + value.GetType().FullName);
        }

        private static string FormatDouble(double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d)) return "0";
            return d.ToString("R", CultureInfo.InvariantCulture);
        }

        private static void WriteObject(StringBuilder sb, Dictionary<string, object> obj, int indent, bool pretty)
        {
            if (obj.Count == 0) { sb.Append("{}"); return; }
            sb.Append('{');
            bool first = true;
            foreach (KeyValuePair<string, object> kv in obj)
            {
                if (!first) sb.Append(',');
                first = false;
                if (pretty) { sb.Append('\n'); AppendIndent(sb, indent + 1); }
                WriteString(sb, kv.Key);
                sb.Append(':');
                if (pretty) sb.Append(' ');
                WriteValue(sb, kv.Value, indent + 1, pretty);
            }
            if (pretty) { sb.Append('\n'); AppendIndent(sb, indent); }
            sb.Append('}');
        }

        private static void WriteArray(StringBuilder sb, List<object> arr, int indent, bool pretty)
        {
            if (arr.Count == 0) { sb.Append("[]"); return; }
            sb.Append('[');
            for (int i = 0; i < arr.Count; i++)
            {
                if (i > 0) sb.Append(',');
                if (pretty) { sb.Append('\n'); AppendIndent(sb, indent + 1); }
                WriteValue(sb, arr[i], indent + 1, pretty);
            }
            if (pretty) { sb.Append('\n'); AppendIndent(sb, indent); }
            sb.Append(']');
        }

        private static void AppendIndent(StringBuilder sb, int indent)
        {
            for (int i = 0; i < indent; i++) sb.Append("  ");
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '"') sb.Append("\\\"");
                else if (c == '\\') sb.Append("\\\\");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\t') sb.Append("\\t");
                else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                else sb.Append(c);
            }
            sb.Append('"');
        }

        // ---------------- typed accessors ----------------
        public static Dictionary<string, object> AsObject(object o)
        {
            return o as Dictionary<string, object>;
        }

        public static string GetString(Dictionary<string, object> o, string key, string fallback)
        {
            object v;
            if (o != null && o.TryGetValue(key, out v) && v is string) return (string)v;
            return fallback;
        }

        public static double GetDouble(Dictionary<string, object> o, string key, double fallback)
        {
            object v;
            if (o != null && o.TryGetValue(key, out v))
            {
                if (v is double) return (double)v;
                if (v is int) return (int)v;
                if (v is long) return (long)v;
                if (v is string) { double d; if (double.TryParse((string)v, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d; }
            }
            return fallback;
        }

        public static int GetInt(Dictionary<string, object> o, string key, int fallback)
        {
            return (int)Math.Round(GetDouble(o, key, fallback));
        }

        public static bool GetBool(Dictionary<string, object> o, string key, bool fallback)
        {
            object v;
            if (o != null && o.TryGetValue(key, out v) && v is bool) return (bool)v;
            return fallback;
        }

        public static List<object> GetArray(Dictionary<string, object> o, string key)
        {
            object v;
            if (o != null && o.TryGetValue(key, out v)) return v as List<object>;
            return null;
        }
    }
}
