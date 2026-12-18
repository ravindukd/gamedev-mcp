// get_scene_info, get_object_info, get_console_logs.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityMcp
{
    static class InspectTools
    {
        // "Errors", "Warning", "exception" -> error / warning / log.
        static string NormalizeLogType(string t)
        {
            var x = (t ?? "").Trim().ToLowerInvariant();
            if (x.EndsWith("s")) x = x.Substring(0, x.Length - 1);
            switch (x)
            {
                case "exception": case "assert": case "err": return "error";
                case "warn": return "warning";
                case "info": case "message": return "log";
                default: return x;
            }
        }

        public static void Register()
        {
            McpTools.Register("get_scene_info",
                "Loaded scenes (or the open prefab stage) as a hierarchy: path, active flag, components, triangle " +
                "counts, prefab source, children. Totals at the end. Use the returned paths as targets for other tools.",
                @"{""root"": {""type"": ""string"", ""description"": ""Hierarchy path to start from (default: all scene roots).""},
                   ""depth"": {""type"": ""integer"", ""description"": ""Levels of children to list (default 4).""},
                   ""components"": {""type"": ""boolean"", ""description"": ""List component type names (default true).""},
                   ""max_objects"": {""type"": ""integer"", ""description"": ""Stop listing after this many objects (default 400).""}}",
                null, SceneInfo);

            McpTools.Register("get_object_info",
                "Details of one GameObject (hierarchy path) or asset (Assets/... path): transform, world bounds, " +
                "every component's serialized properties (as the Inspector shows them), prefab link; for assets the " +
                "type, sub-assets, importer settings and mesh/texture/material details.",
                @"{""target"": {""type"": ""string"", ""description"": ""Hierarchy path like 'Env/House' or asset path like 'Assets/Models/house.glb'.""},
                   ""component"": {""type"": ""string"", ""description"": ""Only this component type (e.g. 'MeshRenderer').""},
                   ""depth"": {""type"": ""integer"", ""description"": ""Nesting depth for struct/array properties (default 2).""}}",
                new[] { "target" }, ObjectInfo);

            McpTools.Register("get_console_logs",
                "Recent Unity Console entries (newest last), including compile errors and logs from before a domain reload.",
                @"{""count"": {""type"": ""integer"", ""description"": ""How many entries (default 50).""},
                   ""types"": {""type"": ""array"", ""items"": {""type"": ""string"", ""enum"": [""error"", ""warning"", ""log""]}, ""description"": ""Filter (default all).""},
                   ""stack"": {""type"": ""boolean"", ""description"": ""Include stack traces (default false).""},
                   ""clear"": {""type"": ""boolean"", ""description"": ""Clear the Console after reading (default false).""}}",
                null, ConsoleLogs);
        }

        // ---------- scene ----------

        static object SceneInfo(Args a)
        {
            int depth = a.Int("depth", 4), max = a.Int("max_objects", 400), listed = 0;
            bool comps = a.Bool("components", true);
            int totalObjects = 0; long totalTris = 0;

            Dictionary<string, object> Node(GameObject go, int level)
            {
                listed++;
                var n = new Dictionary<string, object> { ["name"] = go.name };
                if (!go.activeSelf) n["active"] = false;
                if (comps)
                    n["components"] = go.GetComponents<Component>()
                        .Select(c => c == null ? "(missing script)" : c.GetType().Name)
                        .Where(x => x != "Transform").ToList();
                var mf = go.GetComponent<MeshFilter>();
                if (mf && mf.sharedMesh) n["tris"] = Tris(mf.sharedMesh);
                var smr = go.GetComponent<SkinnedMeshRenderer>();
                if (smr && smr.sharedMesh) n["tris"] = Tris(smr.sharedMesh);
                if (PrefabUtility.IsAnyPrefabInstanceRoot(go))
                    n["prefab"] = AssetDatabase.GetAssetPath(PrefabUtility.GetCorrespondingObjectFromSource(go));
                if (go.transform.childCount > 0)
                {
                    if (level >= depth || listed >= max) n["children"] = $"{go.transform.childCount} (not listed)";
                    else
                    {
                        var kids = new List<object>();
                        foreach (Transform t in go.transform)
                        {
                            if (listed >= max) { kids.Add($"... {go.transform.childCount - kids.Count} more"); break; }
                            kids.Add(Node(t.gameObject, level + 1));
                        }
                        n["children"] = kids;
                    }
                }
                return n;
            }

            List<GameObject> roots;
            if (a.Has("root")) roots = new List<GameObject> { Targets.FindGameObject(a.Str("root")) };
            else roots = Targets.Roots().ToList();

            foreach (var r in roots)
                foreach (var t in r.GetComponentsInChildren<Transform>(true))
                {
                    totalObjects++;
                    var mf = t.GetComponent<MeshFilter>();
                    if (mf && mf.sharedMesh) totalTris += Tris(mf.sharedMesh);
                }

            var scenes = new List<object>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                scenes.Add(new Dictionary<string, object>
                {
                    ["name"] = s.name, ["path"] = s.path, ["loaded"] = s.isLoaded, ["dirty"] = s.isDirty,
                    ["active"] = s == SceneManager.GetActiveScene(), ["roots"] = s.isLoaded ? s.rootCount : 0,
                });
            }
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            return new Dictionary<string, object>
            {
                ["scenes"] = scenes,
                ["prefab_stage"] = stage != null ? stage.assetPath : null,
                ["is_playing"] = EditorApplication.isPlaying,
                ["hierarchy"] = roots.Select(r => (object)Node(r, 1)).ToList(),
                ["totals"] = new Dictionary<string, object> { ["objects"] = totalObjects, ["mesh_triangles"] = totalTris },
            };
        }

        static long Tris(Mesh m)
        {
            long n = 0;
            for (int i = 0; i < m.subMeshCount; i++) n += m.GetIndexCount(i) / 3;
            return n;
        }

        // ---------- object ----------

        static object ObjectInfo(Args a)
        {
            var target = a.Str("target");
            var obj = Targets.Resolve(target);
            int depth = a.Int("depth", 2);
            var only = a.Str("component");
            var info = new Dictionary<string, object> { ["type"] = obj.GetType().Name, ["name"] = obj.name };

            if (obj is GameObject go && !Targets.IsAssetPath(target))
            {
                info["path"] = Describe.Path(go.transform);
                AddGameObject(info, go, only, depth);
                return info;
            }

            var path = AssetDatabase.GetAssetPath(obj);
            info["asset_path"] = path;
            info["guid"] = AssetDatabase.AssetPathToGUID(path);
            if (AssetDatabase.IsValidFolder(path))
            {
                info["contents"] = AssetDatabase.FindAssets("", new[] { path })
                    .Select(AssetDatabase.GUIDToAssetPath).Where(p => System.IO.Path.GetDirectoryName(p)?.Replace('\\', '/') == path)
                    .Distinct().Take(200).ToList();
                return info;
            }
            info["sub_assets"] = AssetDatabase.LoadAllAssetRepresentationsAtPath(path)
                .Where(o => o != null).Select(o => $"{o.GetType().Name} '{o.name}'").Take(100).ToList();
            var importer = AssetImporter.GetAtPath(path);
            if (importer != null && !(importer.GetType() == typeof(AssetImporter)))
                info["importer"] = new Dictionary<string, object> { ["type"] = importer.GetType().Name, ["settings"] = Props.Dump(importer, 1, 80) };
            switch (obj)
            {
                case GameObject prefab:
                    info["prefab_type"] = PrefabUtility.GetPrefabAssetType(prefab).ToString();
                    AddGameObject(info, prefab, only, depth);
                    break;
                case Mesh mesh: info["mesh"] = MeshInfo(mesh); break;
                case Texture2D tex:
                    info["texture"] = new Dictionary<string, object>
                    {
                        ["width"] = tex.width, ["height"] = tex.height, ["format"] = tex.format.ToString(), ["mipmaps"] = tex.mipmapCount,
                    };
                    break;
                case Material mat: info["material"] = MaterialInfo(mat); break;
                default: info["properties"] = Props.Dump(obj, depth); break;
            }
            return info;
        }

        static void AddGameObject(Dictionary<string, object> info, GameObject go, string only, int depth)
        {
            var t = go.transform;
            info["active_self"] = go.activeSelf;
            info["active_in_hierarchy"] = go.activeInHierarchy;
            info["tag"] = go.tag;
            info["layer"] = LayerMask.LayerToName(go.layer);
            var flags = GameObjectUtility.GetStaticEditorFlags(go);
            info["static"] = flags == 0 ? "None" : flags.ToString();
            info["transform"] = new Dictionary<string, object>
            {
                ["local_position"] = McpTools.Vec(t.localPosition), ["local_rotation"] = McpTools.Vec(t.localEulerAngles),
                ["local_scale"] = McpTools.Vec(t.localScale), ["world_position"] = McpTools.Vec(t.position),
                ["parent"] = t.parent ? Describe.Path(t.parent) : null, ["children"] = t.childCount,
            };
            var renderers = go.GetComponentsInChildren<Renderer>();
            if (renderers.Length > 0)
            {
                var b = renderers[0].bounds;
                foreach (var r in renderers.Skip(1)) b.Encapsulate(r.bounds);
                info["world_bounds"] = Describe.Plain(b, 0);
            }
            if (PrefabUtility.IsPartOfPrefabInstance(go))
                info["prefab_source"] = AssetDatabase.GetAssetPath(PrefabUtility.GetCorrespondingObjectFromSource(go));
            var comps = new List<object>();
            foreach (var c in go.GetComponents<Component>())
            {
                if (c == null) { comps.Add(new Dictionary<string, object> { ["type"] = "(missing script)" }); continue; }
                if (only != null && !string.Equals(c.GetType().Name, only, StringComparison.OrdinalIgnoreCase)) continue;
                var entry = new Dictionary<string, object> { ["type"] = c.GetType().Name };
                if (c is Behaviour beh) entry["enabled"] = beh.enabled;
                if (c is MeshFilter mf && mf.sharedMesh) entry["mesh"] = MeshInfo(mf.sharedMesh);
                entry["properties"] = Props.Dump(c, depth);
                comps.Add(entry);
            }
            if (only != null && comps.Count == 0)
                throw new ToolError($"No component '{only}' on {Describe.Path(go.transform)}.");
            info["components"] = comps;
        }

        static Dictionary<string, object> MeshInfo(Mesh m)
        {
            var uvs = Enumerable.Range(0, 8).Where(i => m.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.TexCoord0 + i))
                .Select(i => (object)("uv" + i)).ToList();
            return new Dictionary<string, object>
            {
                ["name"] = m.name, ["vertices"] = m.vertexCount, ["triangles"] = Tris(m), ["submeshes"] = m.subMeshCount,
                ["bounds"] = Describe.Plain(m.bounds, 0), ["uv_channels"] = uvs,
                ["normals"] = m.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.Normal),
                ["tangents"] = m.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.Tangent),
                ["colors"] = m.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.Color),
                ["readable"] = m.isReadable, ["index_format"] = m.indexFormat.ToString(),
            };
        }

        static Dictionary<string, object> MaterialInfo(Material mat)
        {
            var props = new Dictionary<string, object>();
            var shader = mat.shader;
            for (int i = 0; i < shader.GetPropertyCount(); i++)
            {
                var n = shader.GetPropertyName(i);
                switch (shader.GetPropertyType(i))
                {
                    case UnityEngine.Rendering.ShaderPropertyType.Color: props[n] = Describe.Plain(mat.GetColor(n), 0); break;
                    case UnityEngine.Rendering.ShaderPropertyType.Vector: props[n] = Describe.Plain(mat.GetVector(n), 0); break;
                    case UnityEngine.Rendering.ShaderPropertyType.Float:
                    case UnityEngine.Rendering.ShaderPropertyType.Range: props[n] = Math.Round(mat.GetFloat(n), 4); break;
                    case UnityEngine.Rendering.ShaderPropertyType.Texture: props[n] = Props.Ref(mat.GetTexture(n)); break;
                    case UnityEngine.Rendering.ShaderPropertyType.Int: props[n] = mat.GetInteger(n); break;
                }
            }
            return new Dictionary<string, object>
            {
                ["shader"] = shader.name, ["keywords"] = mat.shaderKeywords.ToList(), ["render_queue"] = mat.renderQueue,
                ["properties"] = props,
            };
        }

        // ---------- console ----------

        const int ErrorMask = 1 | 2 | 16 | 64 | 256 | 2048 | 131072 | 1048576 | 2097152 | 4194304;
        const int WarningMask = 128 | 512 | 4096;

        static object ConsoleLogs(Args a)
        {
            int count = Math.Max(1, a.Int("count", 50));
            var types = new HashSet<string>(a.StrList("types").Select(NormalizeLogType));
            bool stack = a.Bool("stack");

            var logEntries = Type.GetType("UnityEditor.LogEntries, UnityEditor")
                             ?? throw new ToolError("Unity's console API (UnityEditor.LogEntries) was not found in this version.");
            var entryType = Type.GetType("UnityEditor.LogEntry, UnityEditor");
            const BindingFlags S = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var start = logEntries.GetMethod("StartGettingEntries", S);
            var end = logEntries.GetMethod("EndGettingEntries", S);
            var getEntry = logEntries.GetMethod("GetEntryInternal", S);
            var msgField = entryType.GetField("message") ?? entryType.GetField("condition");
            var modeField = entryType.GetField("mode");

            var rows = new List<object>();
            int total = (int)start.Invoke(null, null);
            try
            {
                var entry = Activator.CreateInstance(entryType);
                for (int i = total - 1; i >= 0 && rows.Count < count; i--)
                {
                    getEntry.Invoke(null, new[] { (object)i, entry });
                    int mode = Convert.ToInt32(modeField.GetValue(entry));
                    var kind = (mode & ErrorMask) != 0 ? "error" : (mode & WarningMask) != 0 ? "warning" : "log";
                    if (types.Count > 0 && !types.Contains(kind)) continue;
                    var msg = (string)msgField.GetValue(entry) ?? "";
                    if (!stack) msg = msg.Split('\n')[0];
                    rows.Add(new Dictionary<string, object> { ["type"] = kind, ["message"] = msg.TrimEnd() });
                }
            }
            finally { end.Invoke(null, null); }
            rows.Reverse();
            if (a.Bool("clear")) logEntries.GetMethod("Clear", S)?.Invoke(null, null);
            return new Dictionary<string, object> { ["total_in_console"] = total, ["entries"] = rows };
        }
    }
}
