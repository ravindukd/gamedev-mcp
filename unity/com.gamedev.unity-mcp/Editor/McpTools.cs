// Tool registry and result helpers. Tool classes register themselves from
// static Register() methods called by McpTools.EnsureRegistered().
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace UnityMcp
{
    /// <summary>A tool failure reported to the client as an isError result.</summary>
    public class ToolError : Exception
    {
        public ToolError(string message) : base(message) { }
    }

    /// <summary>Explicit MCP tool result (content blocks + isError).</summary>
    public sealed class ToolResult
    {
        public readonly List<object> Content = new List<object>();
        public bool IsError;

        public ToolResult Text(string text)
        {
            Content.Add(new Dictionary<string, object> { ["type"] = "text", ["text"] = text ?? "" });
            return this;
        }

        public ToolResult Image(byte[] png, string mime = "image/png")
        {
            Content.Add(new Dictionary<string, object>
            {
                ["type"] = "image", ["data"] = Convert.ToBase64String(png), ["mimeType"] = mime,
            });
            return this;
        }

        public Dictionary<string, object> ToJson() =>
            new Dictionary<string, object> { ["content"] = Content, ["isError"] = IsError };

        public static ToolResult Error(string message) => new ToolResult { IsError = true }.Text(message);

        /// <summary>Wrap any handler return value: strings as text, others as JSON text.</summary>
        public static ToolResult From(object value)
        {
            if (value is ToolResult r) return r;
            if (value is string s) return new ToolResult().Text(s);
            return new ToolResult().Text(Json.Serialize(value, pretty: true));
        }
    }

    /// <summary>
    /// Returned by a tool that must wait for the editor (compile, import, play mode).
    /// Poll runs on the main thread every editor update; it returns null while
    /// waiting and the final result when done. If a domain reload happens first,
    /// the client gets OnReload as a normal (non-error) text result, or an error
    /// if OnReload is null.
    /// </summary>
    public sealed class Pending
    {
        public Func<object> Poll;
        public double TimeoutSeconds = 300;
        public string OnReload;
        internal double StartedAt;
    }

    /// <summary>Typed access to tool arguments.</summary>
    public sealed class Args
    {
        readonly Dictionary<string, object> d;
        public Args(Dictionary<string, object> values) { d = values ?? new Dictionary<string, object>(); }

        public bool Has(string k) => d.ContainsKey(k) && d[k] != null;
        public object Raw(string k) => d.TryGetValue(k, out var v) ? v : null;

        public string Str(string k, string def = null)
        {
            if (!Has(k)) return def;
            if (d[k] is string s) return s;
            throw new ToolError($"'{k}' must be a string.");
        }

        public bool Bool(string k, bool def = false)
        {
            if (!Has(k)) return def;
            if (d[k] is bool b) return b;
            if (d[k] is string sb && bool.TryParse(sb.Trim(), out var pb)) return pb;
            throw new ToolError($"'{k}' must be a boolean.");
        }

        public double Num(string k, double def = 0)
        {
            if (!Has(k)) return def;
            switch (d[k])
            {
                case long l: return l;
                case double x: return x;
                case string str when double.TryParse(str.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed):
                    return parsed; // agents often send "20"
                default: throw new ToolError($"'{k}' must be a number.");
            }
        }

        public int Int(string k, int def = 0) => (int)Math.Round(Num(k, def));

        public List<object> List(string k)
        {
            if (!Has(k)) return new List<object>();
            if (d[k] is List<object> l) return l;
            throw new ToolError($"'{k}' must be an array.");
        }

        public List<string> StrList(string k)
        {
            if (Has(k) && d[k] is string single)
                return single.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            return List(k).Select(x => x as string ?? throw new ToolError($"'{k}' must be an array of strings.")).ToList();
        }

        public Dictionary<string, object> Obj(string k)
        {
            if (!Has(k)) return new Dictionary<string, object>();
            if (d[k] is Dictionary<string, object> o) return o;
            throw new ToolError($"'{k}' must be an object.");
        }
    }

    /// <summary>Marks a static, parameterless method that registers tools from another assembly.</summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class McpToolRegistrarAttribute : Attribute { }

    public static class McpTools
    {
        sealed class Entry
        {
            public Dictionary<string, object> Def;
            public Func<Args, object> Fn;
            public HashSet<string> Props;
            public List<string> Required;
        }

        // Argument names agents often guess, mapped to the real ones (seen in agent transcripts).
        // Applied only when the real name is not also given.
        static readonly Dictionary<string, Dictionary<string, string>> ArgAliases =
            new Dictionary<string, Dictionary<string, string>>
            {
                ["get_console_logs"] = new Dictionary<string, string>
                {
                    ["type"] = "types", ["filter"] = "types", ["level"] = "types", ["levels"] = "types",
                    ["logType"] = "types", ["log_type"] = "types", ["logTypes"] = "types",
                    ["limit"] = "count", ["n"] = "count", ["max"] = "count",
                    ["stacktrace"] = "stack", ["stack_trace"] = "stack",
                },
                ["run_menu_item"] = new Dictionary<string, string>
                {
                    ["menu_path"] = "path", ["menu"] = "path", ["item"] = "path", ["menuPath"] = "path",
                },
                ["play_mode"] = new Dictionary<string, string> { ["mode"] = "action", ["state"] = "action" },
                ["execute_csharp"] = new Dictionary<string, string> { ["script"] = "code", ["csharp"] = "code" },
                ["get_object_info"] = new Dictionary<string, string> { ["path"] = "target", ["object"] = "target" },
            };

        static readonly List<string> Order = new List<string>();
        static readonly Dictionary<string, Entry> Tools = new Dictionary<string, Entry>();
        static bool registered;
        static volatile bool ready;

        /// <summary>True once every tool is registered; then Definitions() is safe on any thread.</summary>
        public static bool Ready => ready;

        /// <param name="properties">JSON Schema "properties" object as a JSON string.</param>
        public static void Register(string name, string description, string properties,
                                    string[] required, Func<Args, object> fn)
        {
            var props = string.IsNullOrWhiteSpace(properties)
                ? new Dictionary<string, object>()
                : Json.ParseObject(properties);
            var schema = new Dictionary<string, object> { ["type"] = "object", ["properties"] = props };
            var req = (required ?? Array.Empty<string>()).ToList();
            foreach (var r in req)
                if (!props.ContainsKey(r)) throw new ArgumentException($"{name}: required '{r}' not declared");
            if (req.Count > 0) schema["required"] = req.Cast<object>().ToList();
            if (!Tools.ContainsKey(name)) Order.Add(name);
            Tools[name] = new Entry
            {
                Def = new Dictionary<string, object>
                {
                    ["name"] = name, ["description"] = description, ["inputSchema"] = schema,
                },
                Fn = fn, Props = new HashSet<string>(props.Keys), Required = req,
            };
        }

        public static void EnsureRegistered()
        {
            if (registered) return;
            registered = true;
            CoreTools.Register();
            InspectTools.Register();
            AssetTools.Register();
            PreviewTools.Register();
            // Optional tool sets in other assemblies (e.g. run_tests, compiled only with the Test Framework).
            foreach (var m in UnityEditor.TypeCache.GetMethodsWithAttribute<McpToolRegistrarAttribute>())
                if (m.IsStatic && m.GetParameters().Length == 0) m.Invoke(null, null);
            ready = true;
        }

        public static List<object> Definitions()
        {
            EnsureRegistered();
            return Order.Select(n => (object)Tools[n].Def).ToList();
        }

        public static IEnumerable<string> Names => Order;

        /// <summary>Validate and run a tool. Returns ToolResult or Pending.</summary>
        public static object Call(string name, object rawArgs)
        {
            EnsureRegistered();
            if (!Tools.TryGetValue(name ?? "", out var entry))
                throw new ToolError($"Unknown tool: {name}. Available: {string.Join(", ", Order.OrderBy(x => x))}");
            if (rawArgs != null && !(rawArgs is Dictionary<string, object>))
                throw new ToolError("arguments must be an object");
            var args = ApplyAliases(name, (Dictionary<string, object>)rawArgs ?? new Dictionary<string, object>(), entry);
            var missing = entry.Required.Where(k => !args.ContainsKey(k)).ToList();
            if (missing.Count > 0)
                throw new ToolError($"Missing required argument(s): {string.Join(", ", missing)}. {Example(name, entry)}");
            var unknown = args.Keys.Where(k => !entry.Props.Contains(k)).ToList();
            if (unknown.Count > 0)
                throw new ToolError($"Unknown argument(s): {string.Join(", ", unknown)}. " +
                                    $"Accepted: {(entry.Props.Count > 0 ? string.Join(", ", entry.Props) : "none")}. " +
                                    Example(name, entry));
            var value = entry.Fn(new Args(args));
            return value is Pending ? value : ToolResult.From(value);
        }

        static Dictionary<string, object> ApplyAliases(string tool, Dictionary<string, object> args, Entry entry)
        {
            if (!ArgAliases.TryGetValue(tool, out var map)) return args;
            var result = new Dictionary<string, object>(args);
            foreach (var kv in args)
            {
                if (entry.Props.Contains(kv.Key) || !map.TryGetValue(kv.Key, out var real)) continue;
                if (result.ContainsKey(real)) continue; // both given: the real one wins, the alias is reported
                result.Remove(kv.Key);
                result[real] = kv.Value;
            }
            return result;
        }

        /// <summary>A valid call built from the schema, e.g. <c>Example: play_mode {"action": "enter"}</c>.</summary>
        static string Example(string tool, Entry entry)
        {
            var props = (Dictionary<string, object>)((Dictionary<string, object>)entry.Def["inputSchema"])["properties"];
            var keys = entry.Required.Count > 0 ? entry.Required : props.Keys.Take(2).ToList();
            var sample = new Dictionary<string, object>();
            foreach (var k in keys) sample[k] = SampleValue(props[k] as Dictionary<string, object>);
            return $"Example: {tool} {Json.Serialize(sample)}";
        }

        static object SampleValue(Dictionary<string, object> schema)
        {
            if (schema == null) return "...";
            if (schema.TryGetValue("enum", out var e) && e is List<object> en && en.Count > 0) return en[0];
            var type = schema.TryGetValue("type", out var t) ? t as string : null;
            switch (type)
            {
                case "integer": return 10L;
                case "number": return 1.0;
                case "boolean": return true;
                case "object": return new Dictionary<string, object>();
                case "array":
                    return new List<object> { SampleValue(schema.TryGetValue("items", out var it) ? it as Dictionary<string, object> : null) };
                default: return "...";
            }
        }

        // ---------- small shared helpers ----------

        public static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        public static List<object> Vec(UnityEngine.Vector3 v) =>
            new List<object> { Round(v.x), Round(v.y), Round(v.z) };

        public static double Round(float v) => Math.Round(v, 4);

        public static UnityEngine.Vector3 ToVector3(object v, string what)
        {
            if (v is List<object> l && l.Count == 3)
                return new UnityEngine.Vector3(ToFloat(l[0], what), ToFloat(l[1], what), ToFloat(l[2], what));
            throw new ToolError($"{what} must be [x, y, z].");
        }

        public static float ToFloat(object v, string what)
        {
            switch (v)
            {
                case long l: return l;
                case double d: return (float)d;
                default: throw new ToolError($"{what}: expected a number, got {Json.Serialize(v)}.");
            }
        }
    }
}
