// Resolving "target" strings: asset paths (Assets/..., Packages/...) or
// hierarchy paths in loaded scenes / the open prefab stage ("Parent/Child").
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityMcp
{
    public static class Targets
    {
        public static bool IsAssetPath(string t) => t.StartsWith("Assets/") || t.StartsWith("Packages/") || t == "Assets";

        public static UnityEngine.Object Resolve(string target)
        {
            if (string.IsNullOrWhiteSpace(target)) throw new ToolError("target is empty.");
            target = target.Trim();
            if (IsAssetPath(target))
            {
                var asset = AssetDatabase.LoadMainAssetAtPath(target);
                if (asset == null) throw new ToolError($"No asset at '{target}'.");
                return asset;
            }
            return FindGameObject(target);
        }

        public static GameObject ResolveGameObject(string target)
        {
            var o = Resolve(target);
            if (o is GameObject go) return go;
            if (o is Component c) return c.gameObject;
            throw new ToolError($"'{target}' is a {o.GetType().Name}, not a GameObject.");
        }

        /// <summary>Root objects of every loaded scene, or of the prefab being edited.</summary>
        public static IEnumerable<GameObject> Roots()
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null) { yield return stage.prefabContentsRoot; yield break; }
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                if (!s.isLoaded) continue;
                foreach (var r in s.GetRootGameObjects()) yield return r;
            }
        }

        public static GameObject FindGameObject(string path)
        {
            var parts = path.Trim('/').Split('/');
            foreach (var root in Roots())
            {
                if (root.name != parts[0]) continue;
                var t = root.transform;
                for (int i = 1; i < parts.Length && t != null; i++) t = t.Find(parts[i]);
                if (t != null) return t.gameObject;
            }
            if (parts.Length == 1) // bare name: search anywhere, including inactive objects
            {
                var hits = Roots().SelectMany(r => r.GetComponentsInChildren<Transform>(true))
                    .Where(t => t.name == path).Take(5).ToList();
                if (hits.Count == 1) return hits[0].gameObject;
                if (hits.Count > 1)
                    throw new ToolError($"'{path}' is ambiguous; use a full path: " +
                                        string.Join(", ", hits.Select(h => Describe.Path(h))));
            }
            throw new ToolError($"No GameObject at '{path}' in the loaded scenes. Use get_scene_info to list paths, " +
                                "or an asset path starting with Assets/.");
        }
    }
}
