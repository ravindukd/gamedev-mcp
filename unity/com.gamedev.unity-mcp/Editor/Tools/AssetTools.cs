// Asset, prefab, scene and editor-command tools.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.PackageManager;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityMcp
{
    static class AssetTools
    {
        public static void Register()
        {
            McpTools.Register("refresh_assets",
                "Refresh the AssetDatabase (pick up files written to disk) and wait for imports and script " +
                "compilation. Returns compile errors if any. If scripts compiled cleanly Unity reloads its domain: " +
                "the call returns early and the server is back after a few seconds (state from execute_csharp is lost).",
                @"{""force_compile"": {""type"": ""boolean"", ""description"": ""Also request a script recompile even if nothing changed (default false).""}}",
                null, RefreshAssets);

            McpTools.Register("set_properties",
                "Set serialized properties on a GameObject's component (or on an asset such as a material, " +
                "importer or ScriptableObject) the way the Inspector does, with Undo. Keys are property paths " +
                "('m_LocalPosition', 'm_Materials.Array.data[0]', 'localPosition' also works). Values: numbers, " +
                "booleans, strings, enum names, [x,y,z] vectors, [r,g,b,a] colours, [x,y,z] euler angles for " +
                "rotations, and asset or hierarchy paths for object references ('Assets/m.fbx:SubMesh' picks a sub-asset).",
                @"{""target"": {""type"": ""string"", ""description"": ""Hierarchy path or asset path.""},
                   ""component"": {""type"": ""string"", ""description"": ""Component type name, e.g. 'Transform', 'MeshRenderer', 'Light'. Omit for the GameObject itself or an asset.""},
                   ""properties"": {""type"": ""object"", ""description"": ""{property path: value}.""},
                   ""add_if_missing"": {""type"": ""boolean"", ""description"": ""Add the component first if the GameObject lacks it (default false).""}}",
                new[] { "target", "properties" }, SetProperties);

            McpTools.Register("import_asset",
                "Copy a file from disk into the project and import it: models (.fbx, .obj, .glb/.gltf with glTFast), " +
                "textures, audio, etc. .gltf files bring their .bin and image files. Optional importer settings are " +
                "applied before the final import (e.g. {\"m_GlobalScale\": 1, \"m_AddColliders\": true} for models). " +
                "Returns the asset's type, sub-assets and mesh statistics.",
                @"{""source"": {""type"": ""string"", ""description"": ""Absolute path of the file to import.""},
                   ""destination"": {""type"": ""string"", ""description"": ""Assets/ folder (keeps the file name) or full Assets/ file path.""},
                   ""overwrite"": {""type"": ""boolean"", ""description"": ""Replace an existing asset (default false).""},
                   ""settings"": {""type"": ""object"", ""description"": ""Importer serialized properties to set, as in set_properties.""}}",
                new[] { "source", "destination" }, ImportAsset);

            McpTools.Register("create_prefab",
                "Save a prefab asset from a scene GameObject (connecting the scene object to it by default) or from " +
                "an imported model asset (which makes a prefab variant of the model). Creates folders as needed.",
                @"{""source"": {""type"": ""string"", ""description"": ""Hierarchy path of a scene object, or a model/prefab asset path.""},
                   ""path"": {""type"": ""string"", ""description"": ""Destination, e.g. 'Assets/Prefabs/House.prefab'.""},
                   ""connect"": {""type"": ""boolean"", ""description"": ""For scene sources: replace the object with an instance of the new prefab (default true).""},
                   ""add_mesh_colliders"": {""type"": ""boolean"", ""description"": ""Add a MeshCollider to every MeshFilter that has no collider (default false).""},
                   ""overwrite"": {""type"": ""boolean"", ""description"": ""Replace an existing prefab (default false).""}}",
                new[] { "source", "path" }, CreatePrefab);

            McpTools.Register("instantiate",
                "Place a prefab or model asset in the open scene (as a linked prefab instance), with Undo.",
                @"{""asset"": {""type"": ""string"", ""description"": ""Prefab or model asset path.""},
                   ""parent"": {""type"": ""string"", ""description"": ""Hierarchy path of the parent (default scene root).""},
                   ""name"": {""type"": ""string""},
                   ""position"": {""type"": ""array"", ""items"": {""type"": ""number""}, ""description"": ""Local [x,y,z].""},
                   ""rotation"": {""type"": ""array"", ""items"": {""type"": ""number""}, ""description"": ""Local euler [x,y,z] degrees.""},
                   ""scale"": {""type"": ""array"", ""items"": {""type"": ""number""}, ""description"": ""Local [x,y,z].""}}",
                new[] { "asset" }, Instantiate);

            McpTools.Register("open_scene",
                "Open a scene (single or additive), or create a new one. Refuses to discard unsaved changes unless " +
                "save_current or discard is set.",
                @"{""path"": {""type"": ""string"", ""description"": ""Scene asset path, e.g. 'Assets/Scenes/Test.unity'.""},
                   ""create"": {""type"": ""boolean"", ""description"": ""Create a new scene at path (camera + light unless empty is true).""},
                   ""empty"": {""type"": ""boolean"", ""description"": ""With create: no default camera or light.""},
                   ""additive"": {""type"": ""boolean"", ""description"": ""Open alongside the loaded scenes (default false).""},
                   ""save_current"": {""type"": ""boolean"", ""description"": ""Save modified open scenes first.""},
                   ""discard"": {""type"": ""boolean"", ""description"": ""Throw away unsaved changes in open scenes.""}}",
                new[] { "path" }, OpenScene);

            McpTools.Register("save_scene",
                "Save the active scene (or all open scenes). An untitled scene needs a path.",
                @"{""path"": {""type"": ""string"", ""description"": ""Save the active scene to this Assets/... .unity path (save as).""},
                   ""all"": {""type"": ""boolean"", ""description"": ""Save every open scene (default false).""}}",
                null, SaveScene);

            McpTools.Register("run_menu_item",
                "Run an editor menu command by path, e.g. 'GameObject/3D Object/Cube' or 'Edit/Play'.",
                @"{""path"": {""type"": ""string""}}",
                new[] { "path" }, a => EditorApplication.ExecuteMenuItem(a.Str("path"))
                    ? $"Ran '{a.Str("path")}'."
                    : throw new ToolError($"Menu item '{a.Str("path")}' not found or disabled."));

            McpTools.Register("add_package",
                "Install a Unity package with the Package Manager (e.g. 'com.unity.cloud.gltfast' for .glb import, " +
                "'com.unity.render-pipelines.universal@17.0.3', a git URL or 'file:' path) and wait for it to resolve.",
                @"{""package"": {""type"": ""string"", ""description"": ""Package id, id@version, git URL or file: path.""}}",
                new[] { "package" }, AddPackage);
        }

        // ---------- refresh ----------

        static object RefreshAssets(Args a)
        {
            int stamp = CompileWatcher.Stamp;
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            if (a.Bool("force_compile")) CompilationPipeline.RequestScriptCompilation();
            return WaitForCompile(stamp, "Assets refreshed");
        }

        static Pending WaitForCompile(int stamp, string what)
        {
            int frames = 0;
            double start = EditorApplication.timeSinceStartup;
            return new Pending
            {
                TimeoutSeconds = 600,
                OnReload = what + " and scripts compiled without errors; Unity is reloading its domain. " +
                           "The server is back in a few seconds (execute_csharp state was reset).",
                Poll = () =>
                {
                    // Give Unity time to start a compile it schedules after the refresh.
                    if (++frames < 5 || EditorApplication.timeSinceStartup - start < 0.75) return null;
                    if (EditorApplication.isCompiling || EditorApplication.isUpdating || CompileWatcher.InFlight) return null;
                    if (CompileWatcher.Stamp != stamp && CompileWatcher.LastErrors.Length > 0)
                        return ToolResult.Error("Script compilation failed:\n" + CompileWatcher.LastErrors);
                    return CompileWatcher.Stamp != stamp
                        ? what + "; scripts compiled (no domain reload needed)."
                        : what + "; no scripts needed compiling.";
                },
            };
        }

        // ---------- properties ----------

        static object SetProperties(Args a)
        {
            var target = a.Str("target");
            var compName = a.Str("component");
            var values = a.Obj("properties");
            if (values.Count == 0) throw new ToolError("properties is empty.");
            var obj = Targets.Resolve(target);

            UnityEngine.Object dest = obj;
            if (compName != null)
            {
                var go = obj as GameObject ?? throw new ToolError($"'{target}' is not a GameObject; omit component.");
                dest = go.GetComponents<Component>().FirstOrDefault(c => c != null &&
                           string.Equals(c.GetType().Name, compName, StringComparison.OrdinalIgnoreCase));
                if (dest == null)
                {
                    if (!a.Bool("add_if_missing"))
                        throw new ToolError($"No {compName} on '{target}'. Components: " +
                                            string.Join(", ", go.GetComponents<Component>().Where(c => c).Select(c => c.GetType().Name)) +
                                            ". Pass add_if_missing to add it.");
                    var type = FindComponentType(compName);
                    dest = Undo.AddComponent(go, type);
                }
            }
            else if (Targets.IsAssetPath(target) && AssetImporter.GetAtPath(target) is AssetImporter imp &&
                     !(obj is Material) && !(obj is ScriptableObject) && imp.GetType() != typeof(AssetImporter) &&
                     values.Keys.All(k => new SerializedObject(imp).FindProperty(k) != null))
                dest = imp; // importer settings, e.g. m_GlobalScale on a model

            var result = new Dictionary<string, object>();
            using (var so = new SerializedObject(dest))
            {
                foreach (var kv in values) result[kv.Key] = Props.Write(so, kv.Key, kv.Value);
                so.ApplyModifiedProperties(); // records Undo and marks the scene/asset dirty
            }
            if (dest is AssetImporter ai) ai.SaveAndReimport();
            else if (Targets.IsAssetPath(target)) AssetDatabase.SaveAssetIfDirty(dest);
            return new Dictionary<string, object> { ["target"] = dest.GetType().Name + " on " + target, ["values"] = result };
        }

        static Type FindComponentType(string name)
        {
            var hits = TypeCache.GetTypesDerivedFrom<Component>()
                .Where(t => !t.IsAbstract && (t.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || t.FullName == name)).ToList();
            if (hits.Count == 0) throw new ToolError($"No component type named '{name}'.");
            return hits.FirstOrDefault(t => t.Namespace?.StartsWith("UnityEngine") == true) ?? hits[0];
        }

        // ---------- import ----------

        static object ImportAsset(Args a)
        {
            var src = a.Str("source");
            if (!File.Exists(src)) throw new ToolError($"Source file not found: {src}");
            var dest = a.Str("destination").Replace('\\', '/').TrimEnd('/');
            if (!dest.StartsWith("Assets")) throw new ToolError("destination must be inside Assets/.");
            if (string.IsNullOrEmpty(Path.GetExtension(dest)) || AssetDatabase.IsValidFolder(dest))
                dest = dest + "/" + Path.GetFileName(src);
            var folder = Path.GetDirectoryName(dest).Replace('\\', '/');
            EnsureFolder(folder);

            var projectRoot = Path.GetDirectoryName(Application.dataPath);
            var files = new List<(string from, string to)> { (src, dest) };
            if (Path.GetExtension(src).Equals(".gltf", StringComparison.OrdinalIgnoreCase))
                foreach (var uri in GltfUris(src))
                    files.Add((Path.Combine(Path.GetDirectoryName(src), uri), folder + "/" + uri));

            foreach (var (from, to) in files)
            {
                var abs = Path.Combine(projectRoot, to);
                if (File.Exists(abs) && !a.Bool("overwrite"))
                    throw new ToolError($"{to} already exists; pass overwrite to replace it.");
                Directory.CreateDirectory(Path.GetDirectoryName(abs));
                File.Copy(from, abs, true);
            }
            foreach (var (_, to) in files.Skip(1)) AssetDatabase.ImportAsset(to, ImportAssetOptions.ForceSynchronousImport);
            AssetDatabase.ImportAsset(dest, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);

            var settings = a.Obj("settings");
            if (settings.Count > 0)
            {
                var importer = AssetImporter.GetAtPath(dest) ?? throw new ToolError($"No importer for {dest}.");
                using (var so = new SerializedObject(importer))
                {
                    foreach (var kv in settings) Props.Write(so, kv.Key, kv.Value);
                    so.ApplyModifiedPropertiesWithoutUndo();
                }
                importer.SaveAndReimport();
            }

            var main = AssetDatabase.LoadMainAssetAtPath(dest);
            if (main == null || main is DefaultAsset)
            {
                var ext = Path.GetExtension(dest).ToLowerInvariant();
                var hint = ext == ".glb" || ext == ".gltf"
                    ? " Unity needs glTFast for glTF: call add_package with 'com.unity.cloud.gltfast', then import again with overwrite."
                    : "";
                throw new ToolError($"Copied to {dest} but Unity did not import it as a usable asset.{hint}");
            }
            return AssetSummary(dest);
        }

        static IEnumerable<string> GltfUris(string gltfPath)
        {
            var uris = new List<string>();
            try
            {
                var doc = Json.ParseObject(File.ReadAllText(gltfPath));
                foreach (var key in new[] { "buffers", "images" })
                    if (doc.TryGetValue(key, out var arr) && arr is List<object> list)
                        foreach (var item in list.OfType<Dictionary<string, object>>())
                            if (item.TryGetValue("uri", out var u) && u is string s && !s.StartsWith("data:"))
                                uris.Add(Uri.UnescapeDataString(s));
            }
            catch (JsonException) { /* importer will report it */ }
            return uris.Where(u => !u.Contains("..")).Distinct();
        }

        public static Dictionary<string, object> AssetSummary(string path)
        {
            var main = AssetDatabase.LoadMainAssetAtPath(path);
            var all = AssetDatabase.LoadAllAssetsAtPath(path).Where(o => o != null).ToList();
            var meshes = main is GameObject root
                ? root.GetComponentsInChildren<MeshFilter>(true).Select(f => f.sharedMesh)
                    .Concat(root.GetComponentsInChildren<SkinnedMeshRenderer>(true).Select(r => r.sharedMesh))
                    .Where(m => m != null).Distinct().ToList()
                : all.OfType<Mesh>().ToList();
            return new Dictionary<string, object>
            {
                ["path"] = path,
                ["type"] = main.GetType().Name,
                ["importer"] = AssetImporter.GetAtPath(path)?.GetType().Name,
                ["sub_assets"] = all.Where(o => o != main && !(o is Component) && !(o is GameObject) && o.GetType() != typeof(UnityEngine.Object))
                    .GroupBy(o => o.GetType().Name)
                    .ToDictionary(g => g.Key, g => (object)g.Select(o => o.name).Take(30).ToList()),
                ["meshes"] = meshes.Count,
                ["triangles"] = meshes.Sum(m => Enumerable.Range(0, m.subMeshCount).Sum(i => (long)m.GetIndexCount(i) / 3)),
                ["bounds"] = main is GameObject go ? Bounds(go) : null,
            };
        }

        static object Bounds(GameObject go)
        {
            var filters = go.GetComponentsInChildren<MeshFilter>(true).Where(f => f.sharedMesh).ToList();
            if (filters.Count == 0) return null;
            Bounds? b = null;
            foreach (var f in filters)
            {
                var m = go.transform.worldToLocalMatrix * f.transform.localToWorldMatrix; // root space
                var mb = f.sharedMesh.bounds;
                foreach (var c in Corners(mb))
                {
                    var p = m.MultiplyPoint3x4(c);
                    if (b == null) b = new Bounds(p, Vector3.zero);
                    else { var x = b.Value; x.Encapsulate(p); b = x; }
                }
            }
            return Describe.Plain(b.Value, 0);
        }

        static IEnumerable<Vector3> Corners(Bounds b)
        {
            for (int i = 0; i < 8; i++)
                yield return b.center + Vector3.Scale(b.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
        }

        public static void EnsureFolder(string folder)
        {
            folder = folder.Replace('\\', '/').TrimEnd('/');
            if (AssetDatabase.IsValidFolder(folder)) return;
            if (!folder.StartsWith("Assets")) throw new ToolError($"Folder must be inside Assets/: {folder}");
            var parent = Path.GetDirectoryName(folder).Replace('\\', '/');
            EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, Path.GetFileName(folder));
        }

        // ---------- prefabs ----------

        static object CreatePrefab(Args a)
        {
            var source = a.Str("source");
            var path = a.Str("path").Replace('\\', '/');
            if (!path.StartsWith("Assets/") || !path.EndsWith(".prefab")) throw new ToolError("path must be Assets/....prefab");
            if (AssetDatabase.LoadMainAssetAtPath(path) != null && !a.Bool("overwrite"))
                throw new ToolError($"{path} already exists; pass overwrite to replace it.");
            EnsureFolder(Path.GetDirectoryName(path));

            GameObject saved;
            if (Targets.IsAssetPath(source))
            {
                var asset = AssetDatabase.LoadMainAssetAtPath(source) as GameObject
                            ?? throw new ToolError($"{source} is not a model or prefab asset.");
                var temp = (GameObject)PrefabUtility.InstantiatePrefab(asset);
                try
                {
                    temp.name = Path.GetFileNameWithoutExtension(path);
                    if (a.Bool("add_mesh_colliders")) AddMeshColliders(temp);
                    saved = PrefabUtility.SaveAsPrefabAsset(temp, path, out bool ok);
                    if (!ok) throw new ToolError($"Unity could not save {path}.");
                }
                finally { UnityEngine.Object.DestroyImmediate(temp); }
            }
            else
            {
                var go = Targets.FindGameObject(source);
                if (a.Bool("add_mesh_colliders")) AddMeshColliders(go);
                bool ok;
                saved = a.Bool("connect", true)
                    ? PrefabUtility.SaveAsPrefabAssetAndConnect(go, path, InteractionMode.UserAction, out ok)
                    : PrefabUtility.SaveAsPrefabAsset(go, path, out ok);
                if (!ok) throw new ToolError($"Unity could not save {path}.");
            }
            var summary = AssetSummary(path);
            summary["prefab_type"] = PrefabUtility.GetPrefabAssetType(saved).ToString();
            summary["colliders"] = saved.GetComponentsInChildren<Collider>(true).Length;
            return summary;
        }

        static void AddMeshColliders(GameObject root)
        {
            foreach (var f in root.GetComponentsInChildren<MeshFilter>(true))
                if (f.sharedMesh && !f.GetComponent<Collider>())
                    f.gameObject.AddComponent<MeshCollider>().sharedMesh = f.sharedMesh;
        }

        static object Instantiate(Args a)
        {
            var asset = AssetDatabase.LoadMainAssetAtPath(a.Str("asset")) as GameObject
                        ?? throw new ToolError($"{a.Str("asset")} is not a prefab or model asset.");
            var parent = a.Has("parent") ? Targets.FindGameObject(a.Str("parent")).transform : null;
            var go = (GameObject)PrefabUtility.InstantiatePrefab(asset, parent ? parent.gameObject.scene : SceneManager.GetActiveScene());
            if (parent) go.transform.SetParent(parent, false);
            if (a.Has("name")) go.name = a.Str("name");
            if (a.Has("position")) go.transform.localPosition = McpTools.ToVector3(a.Raw("position"), "position");
            if (a.Has("rotation")) go.transform.localEulerAngles = McpTools.ToVector3(a.Raw("rotation"), "rotation");
            if (a.Has("scale")) go.transform.localScale = McpTools.ToVector3(a.Raw("scale"), "scale");
            Undo.RegisterCreatedObjectUndo(go, "MCP instantiate " + go.name);
            EditorSceneManager.MarkSceneDirty(go.scene);
            return $"Created '{Describe.Path(go.transform)}' from {a.Str("asset")}.";
        }

        // ---------- scenes ----------

        static object OpenScene(Args a)
        {
            var path = a.Str("path").Replace('\\', '/');
            if (!path.EndsWith(".unity")) throw new ToolError("path must end with .unity");
            bool additive = a.Bool("additive");
            if (!additive)
            {
                var dirty = Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).Where(s => s.isDirty).ToList();
                if (dirty.Count > 0)
                {
                    if (a.Bool("save_current"))
                    {
                        if (dirty.Any(s => string.IsNullOrEmpty(s.path)))
                            throw new ToolError("An open scene is untitled; save it with save_scene and a path first.");
                        EditorSceneManager.SaveScenes(dirty.ToArray());
                    }
                    else if (!a.Bool("discard"))
                        throw new ToolError("Open scenes have unsaved changes (" + string.Join(", ", dirty.Select(s => s.name == "" ? "Untitled" : s.name)) +
                                            "). Pass save_current or discard.");
                }
            }
            Scene scene;
            if (a.Bool("create"))
            {
                if (File.Exists(Path.Combine(Path.GetDirectoryName(Application.dataPath), path)))
                    throw new ToolError($"{path} already exists; open it without create.");
                EnsureFolder(Path.GetDirectoryName(path));
                scene = EditorSceneManager.NewScene(a.Bool("empty") ? NewSceneSetup.EmptyScene : NewSceneSetup.DefaultGameObjects,
                                                    additive ? NewSceneMode.Additive : NewSceneMode.Single);
                if (!EditorSceneManager.SaveScene(scene, path)) throw new ToolError($"Could not save {path}.");
            }
            else
            {
                if (AssetDatabase.LoadAssetAtPath<SceneAsset>(path) == null) throw new ToolError($"No scene at {path}.");
                scene = EditorSceneManager.OpenScene(path, additive ? OpenSceneMode.Additive : OpenSceneMode.Single);
            }
            return $"Opened {scene.path} ({scene.rootCount} root objects{(additive ? ", additive" : "")}).";
        }

        static object SaveScene(Args a)
        {
            if (a.Bool("all"))
            {
                var untitled = Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt)
                    .Where(s => s.isLoaded && string.IsNullOrEmpty(s.path)).ToList();
                if (untitled.Count > 0) throw new ToolError("An open scene is untitled; save it with a path first.");
                return EditorSceneManager.SaveOpenScenes() ? "Saved all open scenes." : throw new ToolError("Saving failed.");
            }
            var scene = SceneManager.GetActiveScene();
            var path = a.Str("path");
            if (path == null && string.IsNullOrEmpty(scene.path))
                throw new ToolError("The active scene is untitled; pass a path like 'Assets/Scenes/Main.unity'.");
            if (path != null)
            {
                if (!path.StartsWith("Assets/") || !path.EndsWith(".unity")) throw new ToolError("path must be Assets/....unity");
                EnsureFolder(Path.GetDirectoryName(path));
            }
            if (!EditorSceneManager.SaveScene(scene, path ?? scene.path)) throw new ToolError("Saving failed.");
            return $"Saved {SceneManager.GetActiveScene().path}.";
        }

        // ---------- packages ----------

        static object AddPackage(Args a)
        {
            var request = Client.Add(a.Str("package"));
            int stamp = CompileWatcher.Stamp;
            Pending compileWait = null;
            return new Pending
            {
                TimeoutSeconds = 900,
                OnReload = $"Installed {a.Str("package")}; Unity is compiling and reloading. The server is back in a few seconds.",
                Poll = () =>
                {
                    if (!request.IsCompleted) return null;
                    if (request.Status == StatusCode.Failure)
                        return ToolResult.Error($"Package Manager: {request.Error?.message}");
                    compileWait = compileWait ?? WaitForCompile(stamp, $"Installed {request.Result.name}@{request.Result.version}");
                    return compileWait.Poll();
                },
            };
        }
    }
}
