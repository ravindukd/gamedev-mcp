// Turns arbitrary values into short, readable text or JSON-friendly objects.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace UnityMcp
{
    public static class Describe
    {
        public static string Value(object v)
        {
            var plain = Plain(v, 0);
            return plain is string s ? s : Json.Serialize(plain, pretty: true);
        }

        /// <summary>Convert to string / number / bool / list / dict for JSON output.</summary>
        public static object Plain(object v, int depth)
        {
            switch (v)
            {
                case null: return null;
                case string _: case bool _: case int _: case long _: case float _: case double _:
                case short _: case byte _: case uint _: case ulong _: case decimal _:
                    return v;
                case Enum e: return e.ToString();
                case Vector2 v2: return new List<object> { R(v2.x), R(v2.y) };
                case Vector3 v3: return McpTools.Vec(v3);
                case Vector4 v4: return new List<object> { R(v4.x), R(v4.y), R(v4.z), R(v4.w) };
                case Quaternion q: return McpTools.Vec(q.eulerAngles);
                case Color c: return new List<object> { R(c.r), R(c.g), R(c.b), R(c.a) };
                case Bounds b: return new Dictionary<string, object> { ["center"] = McpTools.Vec(b.center), ["size"] = McpTools.Vec(b.size) };
                case GameObject go: return $"GameObject '{Path(go.transform)}'";
                case Component comp: return comp ? $"{comp.GetType().Name} on '{Path(comp.transform)}'" : "null (destroyed)";
                case UnityEngine.Object uo:
                    if (!uo) return "null (destroyed)";
                    var ap = AssetDatabase.GetAssetPath(uo);
                    return $"{uo.GetType().Name} '{uo.name}'" + (string.IsNullOrEmpty(ap) ? "" : $" ({ap})");
                case IDictionary dict when depth < 4:
                {
                    var d = new Dictionary<string, object>();
                    foreach (DictionaryEntry kv in dict)
                    {
                        if (d.Count >= 200) { d["..."] = $"{dict.Count - 200} more"; break; }
                        d[Convert.ToString(kv.Key, CultureInfo.InvariantCulture)] = Plain(kv.Value, depth + 1);
                    }
                    return d;
                }
                case IEnumerable seq when depth < 4:
                {
                    var list = new List<object>();
                    foreach (var item in seq)
                    {
                        if (list.Count >= 200) { list.Add("..."); break; }
                        list.Add(Plain(item, depth + 1));
                    }
                    return list;
                }
                default:
                    return Convert.ToString(v, CultureInfo.InvariantCulture);
            }
        }

        static double R(float f) => Math.Round(f, 4);

        public static string Path(Transform t)
        {
            var parts = new List<string>();
            for (var x = t; x != null; x = x.parent) parts.Add(x.name);
            parts.Reverse();
            return string.Join("/", parts);
        }
    }
}
