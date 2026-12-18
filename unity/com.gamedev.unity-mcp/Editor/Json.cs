// Minimal JSON reader/writer. Parsed values are Dictionary<string, object>,
// List<object>, string, long, double, bool or null. No dependencies, so the
// package works in any project.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace UnityMcp
{
    public class JsonException : Exception
    {
        public JsonException(string message) : base(message) { }
    }

    public static class Json
    {
        // ---------- parse ----------

        public static object Parse(string text)
        {
            var p = new Parser(text);
            p.SkipWs();
            var value = p.ReadValue(0);
            p.SkipWs();
            if (!p.AtEnd) throw new JsonException($"Unexpected data at position {p.Pos}.");
            return value;
        }

        public static Dictionary<string, object> ParseObject(string text)
        {
            return Parse(text) as Dictionary<string, object>
                   ?? throw new JsonException("Expected a JSON object.");
        }

        class Parser
        {
            readonly string s;
            public int Pos;
            public Parser(string text) { s = text ?? ""; }
            public bool AtEnd => Pos >= s.Length;

            public void SkipWs()
            {
                while (Pos < s.Length && (s[Pos] == ' ' || s[Pos] == '\t' || s[Pos] == '\n' || s[Pos] == '\r')) Pos++;
            }

            char Peek() => Pos < s.Length ? s[Pos] : '\0';

            void Expect(char c)
            {
                if (Peek() != c) throw new JsonException($"Expected '{c}' at position {Pos}.");
                Pos++;
            }

            public object ReadValue(int depth)
            {
                if (depth > 256) throw new JsonException("JSON nested too deeply.");
                SkipWs();
                char c = Peek();
                switch (c)
                {
                    case '{': return ReadObject(depth);
                    case '[': return ReadArray(depth);
                    case '"': return ReadString();
                    case 't': Word("true"); return true;
                    case 'f': Word("false"); return false;
                    case 'n': Word("null"); return null;
                    default:
                        if (c == '-' || (c >= '0' && c <= '9')) return ReadNumber();
                        throw new JsonException($"Unexpected character at position {Pos}.");
                }
            }

            void Word(string w)
            {
                if (string.CompareOrdinal(s, Pos, w, 0, w.Length) != 0)
                    throw new JsonException($"Invalid literal at position {Pos}.");
                Pos += w.Length;
            }

            Dictionary<string, object> ReadObject(int depth)
            {
                var d = new Dictionary<string, object>();
                Expect('{');
                SkipWs();
                if (Peek() == '}') { Pos++; return d; }
                while (true)
                {
                    SkipWs();
                    if (Peek() != '"') throw new JsonException($"Expected a key at position {Pos}.");
                    string key = ReadString();
                    SkipWs();
                    Expect(':');
                    d[key] = ReadValue(depth + 1);
                    SkipWs();
                    if (Peek() == ',') { Pos++; continue; }
                    Expect('}');
                    return d;
                }
            }

            List<object> ReadArray(int depth)
            {
                var list = new List<object>();
                Expect('[');
                SkipWs();
                if (Peek() == ']') { Pos++; return list; }
                while (true)
                {
                    list.Add(ReadValue(depth + 1));
                    SkipWs();
                    if (Peek() == ',') { Pos++; continue; }
                    Expect(']');
                    return list;
                }
            }

            string ReadString()
            {
                Expect('"');
                var sb = new StringBuilder();
                while (true)
                {
                    if (Pos >= s.Length) throw new JsonException("Unterminated string.");
                    char c = s[Pos++];
                    if (c == '"') return sb.ToString();
                    if (c != '\\') { sb.Append(c); continue; }
                    if (Pos >= s.Length) throw new JsonException("Unterminated escape.");
                    char e = s[Pos++];
                    switch (e)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (Pos + 4 > s.Length) throw new JsonException("Bad \\u escape.");
                            sb.Append((char)int.Parse(s.Substring(Pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                            Pos += 4;
                            break;
                        default: throw new JsonException($"Bad escape at position {Pos - 1}.");
                    }
                }
            }

            object ReadNumber()
            {
                int start = Pos;
                if (Peek() == '-') Pos++;
                while (Pos < s.Length && "0123456789+-.eE".IndexOf(s[Pos]) >= 0) Pos++;
                string num = s.Substring(start, Pos - start);
                if (num.IndexOfAny(new[] { '.', 'e', 'E' }) < 0 &&
                    long.TryParse(num, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
                    return l;
                if (double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                    return d;
                throw new JsonException($"Bad number at position {start}.");
            }
        }

        // ---------- write ----------

        public static string Serialize(object value, bool pretty = false)
        {
            var sb = new StringBuilder();
            Write(sb, value, pretty ? 0 : -1, 0);
            return sb.ToString();
        }

        static void Newline(StringBuilder sb, int indent, int level)
        {
            if (indent < 0) return;
            sb.Append('\n');
            sb.Append(' ', level);
        }

        static void Write(StringBuilder sb, object v, int indent, int level)
        {
            if (level > 64) { sb.Append("\"<max depth>\""); return; }
            switch (v)
            {
                case null: sb.Append("null"); return;
                case string str: WriteString(sb, str); return;
                case bool b: sb.Append(b ? "true" : "false"); return;
                case char ch: WriteString(sb, ch.ToString()); return;
                case float f: WriteDouble(sb, f); return;
                case double d: WriteDouble(sb, d); return;
                case decimal m: sb.Append(m.ToString(CultureInfo.InvariantCulture)); return;
                case Enum e: WriteString(sb, e.ToString()); return;
                case sbyte _: case byte _: case short _: case ushort _: case int _: case uint _: case long _: case ulong _:
                    sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture)); return;
                case IDictionary dict:
                {
                    sb.Append('{');
                    bool first = true;
                    foreach (DictionaryEntry kv in dict)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        Newline(sb, indent, level + 1);
                        WriteString(sb, Convert.ToString(kv.Key, CultureInfo.InvariantCulture));
                        sb.Append(indent >= 0 ? ": " : ":");
                        Write(sb, kv.Value, indent, level + 1);
                    }
                    if (!first) Newline(sb, indent, level);
                    sb.Append('}');
                    return;
                }
                case IList list when indent >= 0 && list.Count <= 8 && IsFlat(list):
                    // Short arrays of numbers/strings stay on one line (vectors, colours).
                    sb.Append('[');
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (i > 0) sb.Append(", ");
                        Write(sb, list[i], -1, level + 1);
                    }
                    sb.Append(']');
                    return;
                case IEnumerable seq:
                {
                    sb.Append('[');
                    bool first = true;
                    foreach (var item in seq)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        Newline(sb, indent, level + 1);
                        Write(sb, item, indent, level + 1);
                    }
                    if (!first) Newline(sb, indent, level);
                    sb.Append(']');
                    return;
                }
                default:
                    WriteString(sb, Convert.ToString(v, CultureInfo.InvariantCulture));
                    return;
            }
        }

        static bool IsFlat(IList list)
        {
            foreach (var x in list)
                if (x is IDictionary || (x is IEnumerable && !(x is string)) || (x is string str && str.Length > 40)) return false;
            return true;
        }

        static void WriteDouble(StringBuilder sb, double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d)) { sb.Append("null"); return; }
            sb.Append(d.ToString("R", CultureInfo.InvariantCulture));
        }

        static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }
    }
}
