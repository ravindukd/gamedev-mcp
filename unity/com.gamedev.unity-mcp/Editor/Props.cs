// Reading and writing serialized properties (the Inspector's view of any
// component or asset) as plain JSON values.
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace UnityMcp
{
    public static class Props
    {
        static readonly HashSet<string> Skip = new HashSet<string> { "m_ObjectHideFlags", "m_Script", "m_CorrespondingSourceObject",
            "m_PrefabInstance", "m_PrefabAsset", "m_GameObject", "m_EditorHideFlags", "m_EditorClassIdentifier" };

        /// <summary>Visible serialized properties as {path: value}, nested to maxDepth.</summary>
        public static Dictionary<string, object> Dump(UnityEngine.Object obj, int maxDepth = 2, int maxProps = 150)
        {
            var result = new Dictionary<string, object>();
            using (var so = new SerializedObject(obj))
            {
                var it = so.GetIterator();
                bool enter = true;
                while (it.NextVisible(enter))
                {
                    enter = false;
                    if (Skip.Contains(it.name) || it.depth > 0) continue;
                    if (result.Count >= maxProps) { result["..."] = "more properties omitted"; break; }
                    result[it.propertyPath] = Read(it.Copy(), maxDepth);
                }
            }
            return result;
        }

        public static object Read(SerializedProperty p, int depth)
        {
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: return p.longValue;
                case SerializedPropertyType.Boolean: return p.boolValue;
                case SerializedPropertyType.Float: return Math.Round(p.doubleValue, 5);
                case SerializedPropertyType.String: return p.stringValue;
                case SerializedPropertyType.Color: return Describe.Plain(p.colorValue, 0);
                case SerializedPropertyType.ObjectReference: return Ref(p.objectReferenceValue);
                case SerializedPropertyType.LayerMask: return p.intValue;
                case SerializedPropertyType.Enum:
                    return p.enumValueIndex >= 0 && p.enumValueIndex < p.enumDisplayNames.Length
                        ? p.enumNames[p.enumValueIndex] : (object)p.intValue;
                case SerializedPropertyType.Vector2: return Describe.Plain(p.vector2Value, 0);
                case SerializedPropertyType.Vector3: return Describe.Plain(p.vector3Value, 0);
                case SerializedPropertyType.Vector4: return Describe.Plain(p.vector4Value, 0);
                case SerializedPropertyType.Quaternion: return Describe.Plain(p.quaternionValue, 0);
                case SerializedPropertyType.Vector2Int: return new List<object> { p.vector2IntValue.x, p.vector2IntValue.y };
                case SerializedPropertyType.Vector3Int:
                    return new List<object> { p.vector3IntValue.x, p.vector3IntValue.y, p.vector3IntValue.z };
                case SerializedPropertyType.Rect:
                    return new List<object> { p.rectValue.x, p.rectValue.y, p.rectValue.width, p.rectValue.height };
                case SerializedPropertyType.Bounds: return Describe.Plain(p.boundsValue, 0);
                case SerializedPropertyType.ArraySize: return p.intValue;
                case SerializedPropertyType.Character: return ((char)p.intValue).ToString();
                case SerializedPropertyType.AnimationCurve: return $"AnimationCurve ({p.animationCurveValue?.length ?? 0} keys)";
                case SerializedPropertyType.Gradient: return "Gradient";
                case SerializedPropertyType.ManagedReference: return p.managedReferenceFullTypename;
            }
            if (p.isArray && p.propertyType == SerializedPropertyType.Generic)
            {
                if (depth <= 0) return $"[{p.arraySize} items]";
                var list = new List<object>();
                for (int i = 0; i < Math.Min(p.arraySize, 32); i++) list.Add(Read(p.GetArrayElementAtIndex(i), depth - 1));
                if (p.arraySize > 32) list.Add($"... {p.arraySize - 32} more");
                return list;
            }
            if (p.hasVisibleChildren)
            {
                if (depth <= 0) return "{...}";
                var d = new Dictionary<string, object>();
                var end = p.GetEndProperty();
                var child = p.Copy();
                bool enter = true;
                while (child.NextVisible(enter) && !SerializedProperty.EqualContents(child, end))
                {
                    enter = false;
                    d[child.name] = Read(child.Copy(), depth - 1);
                }
                return d;
            }
            return p.type;
        }

        public static object Ref(UnityEngine.Object o)
        {
            if (o == null) return null;
            var path = AssetDatabase.GetAssetPath(o);
            if (!string.IsNullOrEmpty(path))
                return AssetDatabase.IsMainAsset(o) ? path : $"{path} ({o.GetType().Name} '{o.name}')";
            if (o is GameObject go) return Describe.Path(go.transform);
            if (o is Component c) return $"{Describe.Path(c.transform)} ({c.GetType().Name})";
            return $"{o.GetType().Name} '{o.name}'";
        }

        // ---------- write ----------

        /// <summary>Set one property from a JSON value. Returns the new value as read back.</summary>
        public static object Write(SerializedObject so, string path, object value)
        {
            var p = so.FindProperty(path) ?? so.FindProperty("m_" + char.ToUpperInvariant(path[0]) + path.Substring(1));
            if (p == null)
            {
                var names = new List<string>();
                var it = so.GetIterator();
                bool enter = true;
                while (it.NextVisible(enter)) { enter = false; if (!Skip.Contains(it.name)) names.Add(it.propertyPath); }
                throw new ToolError($"No property '{path}' on {so.targetObject.GetType().Name}. " +
                                    $"Properties: {string.Join(", ", names.Take(60))}");
            }
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer:
                case SerializedPropertyType.LayerMask:
                case SerializedPropertyType.ArraySize:
                    p.longValue = (long)Math.Round(Num(value, path)); break;
                case SerializedPropertyType.Boolean:
                    p.boolValue = value is bool b ? b : throw new ToolError($"{path}: expected true/false."); break;
                case SerializedPropertyType.Float: p.doubleValue = Num(value, path); break;
                case SerializedPropertyType.String: p.stringValue = value as string ?? Json.Serialize(value); break;
                case SerializedPropertyType.Enum:
                    if (value is string es)
                    {
                        int idx = MatchEnum(p.enumNames, es);
                        if (idx < 0) idx = MatchEnum(p.enumDisplayNames, es);
                        if (idx < 0) throw new ToolError($"{path}: '{es}' is not one of {string.Join(", ", p.enumNames)}.");
                        p.enumValueIndex = idx;
                    }
                    else p.intValue = (int)Num(value, path);
                    break;
                case SerializedPropertyType.Color:
                {
                    var f = Floats(value, path, 3, 4);
                    p.colorValue = new Color(f[0], f[1], f[2], f.Length > 3 ? f[3] : 1f); break;
                }
                case SerializedPropertyType.Vector2: { var f = Floats(value, path, 2, 2); p.vector2Value = new Vector2(f[0], f[1]); break; }
                case SerializedPropertyType.Vector3: { var f = Floats(value, path, 3, 3); p.vector3Value = new Vector3(f[0], f[1], f[2]); break; }
                case SerializedPropertyType.Vector4: { var f = Floats(value, path, 4, 4); p.vector4Value = new Vector4(f[0], f[1], f[2], f[3]); break; }
                case SerializedPropertyType.Quaternion: { var f = Floats(value, path, 3, 3); p.quaternionValue = Quaternion.Euler(f[0], f[1], f[2]); break; }
                case SerializedPropertyType.Vector2Int: { var f = Floats(value, path, 2, 2); p.vector2IntValue = new Vector2Int((int)f[0], (int)f[1]); break; }
                case SerializedPropertyType.Vector3Int: { var f = Floats(value, path, 3, 3); p.vector3IntValue = new Vector3Int((int)f[0], (int)f[1], (int)f[2]); break; }
                case SerializedPropertyType.ObjectReference:
                    p.objectReferenceValue = value == null ? null : ResolveRef(value as string ?? throw new ToolError($"{path}: expected an asset path or hierarchy path."), p);
                    break;
                default:
                    throw new ToolError($"{path}: setting {p.propertyType} properties is not supported; use execute_csharp.");
            }
            return Read(p, 1);
        }

        static UnityEngine.Object ResolveRef(string target, SerializedProperty p)
        {
            // "Assets/x.fbx:MeshName" picks a sub-asset (meshes and materials inside models).
            if (Targets.IsAssetPath(target) && target.Contains(":"))
            {
                var parts = target.Split(new[] { ':' }, 2);
                var sub = AssetDatabase.LoadAllAssetsAtPath(parts[0]).FirstOrDefault(o => o.name == parts[1]);
                return sub ?? throw new ToolError($"No sub-asset '{parts[1]}' in {parts[0]}.");
            }
            var obj = Targets.Resolve(target);
            // A GameObject given for a component-typed field: pick the matching component.
            var typeName = p.type.Replace("PPtr<$", "").Replace("PPtr<", "").TrimEnd('>');
            if (obj is GameObject go && typeName != "GameObject")
            {
                var comp = go.GetComponents<Component>().FirstOrDefault(c => c != null && c.GetType().Name == typeName);
                if (comp != null) return comp;
            }
            if (Targets.IsAssetPath(target) && typeName != "Object" && obj.GetType().Name != typeName)
            {
                var sub = AssetDatabase.LoadAllAssetsAtPath(target).FirstOrDefault(o => o.GetType().Name == typeName);
                if (sub != null) return sub;
            }
            return obj;
        }

        // Exact, then ignoring case/spaces, then a unique prefix ("Soft" -> "Soft Shadows").
        static int MatchEnum(string[] names, string value)
        {
            string Norm(string x) => new string(x.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
            int i = Array.IndexOf(names, value);
            if (i >= 0) return i;
            var v = Norm(value);
            i = Array.FindIndex(names, n => Norm(n) == v);
            if (i >= 0) return i;
            var hits = Enumerable.Range(0, names.Length).Where(k => Norm(names[k]).StartsWith(v)).ToList();
            return hits.Count == 1 ? hits[0] : -1;
        }

        static double Num(object v, string what)
        {
            switch (v)
            {
                case long l: return l;
                case double d: return d;
                case bool b: return b ? 1 : 0;
                default: throw new ToolError($"{what}: expected a number.");
            }
        }

        static float[] Floats(object v, string what, int min, int max)
        {
            if (v is List<object> l && l.Count >= min && l.Count <= max)
                return l.Select(x => (float)Num(x, what)).ToArray();
            throw new ToolError($"{what}: expected an array of {min}{(max != min ? "-" + max : "")} numbers.");
        }
    }
}
