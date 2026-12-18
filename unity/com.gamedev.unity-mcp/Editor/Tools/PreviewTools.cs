// render_preview, play_mode, capture_game.
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace UnityMcp
{
    static class PreviewTools
    {
        static readonly Dictionary<string, Vector3> ViewDirs = new Dictionary<string, Vector3>
        {
            // Direction from the target to the camera. Unity models face +Z, so "front" looks at that face.
            ["iso"] = new Vector3(1f, 0.8f, 1f), ["iso_back"] = new Vector3(-1f, 0.8f, -1f),
            ["front"] = Vector3.forward, ["back"] = Vector3.back, ["left"] = Vector3.left, ["right"] = Vector3.right,
            ["top"] = Vector3.up, ["bottom"] = Vector3.down,
        };
        const int IsolateLayer = 31;

        public static void Register()
        {
            McpTools.Register("render_preview",
                "Render PNG previews. By default auto-frames a target (or the whole scene) from named views: iso, " +
                "iso_back (perspective) and front, back, left, right, top, bottom (orthographic; 'front' looks at the " +
                "+Z face, which is forward in Unity). Or render through a scene camera, or from the Scene view's " +
                "current angle. Works with Built-in, URP and HDRP. Scene lights are used; a temporary light is added if " +
                "the scene has none.",
                @"{""target"": {""type"": ""string"", ""description"": ""Hierarchy path or prefab/model asset path to frame (default: everything in the scene).""},
                   ""views"": {""type"": ""array"", ""items"": {""type"": ""string"", ""enum"": [""iso"", ""iso_back"", ""front"", ""back"", ""left"", ""right"", ""top"", ""bottom""]}, ""description"": ""Default ['iso'].""},
                   ""isolate"": {""type"": ""boolean"", ""description"": ""Render only the target, hiding everything else (default false; always true for assets).""},
                   ""camera"": {""type"": ""string"", ""description"": ""Render through this scene Camera (hierarchy path) instead of auto-framing.""},
                   ""scene_view"": {""type"": ""boolean"", ""description"": ""Render from the Scene view's current camera angle.""},
                   ""skybox"": {""type"": ""boolean"", ""description"": ""Use the scene's skybox instead of a flat grey background (default false).""},
                   ""max_size"": {""type"": ""integer"", ""description"": ""Image width/height in pixels (default 768, max 2048).""}}",
                null, RenderPreview);

            McpTools.Register("play_mode",
                "Enter, exit, pause or resume Play mode, or report its state. Entering usually reloads scripts: " +
                "the call returns when play starts (or right before a domain reload), then poll get_app_info.",
                @"{""action"": {""type"": ""string"", ""enum"": [""enter"", ""exit"", ""pause"", ""resume"", ""step"", ""status""]}}",
                new[] { "action" }, PlayMode);

            McpTools.Register("capture_game",
                "Screenshot of the Game view while playing (including UI). Outside Play mode renders the main camera.",
                @"{""max_size"": {""type"": ""integer"", ""description"": ""Longest side in pixels (default 1024).""}}",
                null, CaptureGame);
        }

        // ---------- render_preview ----------

        static object RenderPreview(Args a)
        {
            int size = Mathf.Clamp(a.Int("max_size", 768), 64, 2048);
            bool skybox = a.Bool("skybox");
            var result = new ToolResult();
            var cleanup = new List<UnityEngine.Object>();
            var restoreLayers = new List<(GameObject, int)>();
            try
            {
                EnsureLight(cleanup);
                if (a.Has("camera"))
                {
                    var cam = Targets.ResolveGameObject(a.Str("camera")).GetComponent<Camera>()
                              ?? throw new ToolError($"'{a.Str("camera")}' has no Camera component.");
                    int h = Mathf.RoundToInt(size / Mathf.Max(0.1f, cam.aspect));
                    result.Image(RenderCamera(cam, size, Mathf.Clamp(h, 16, 2048)));
                    return result.Text($"Rendered camera '{a.Str("camera")}' ({size}x{h}).");
                }
                if (a.Bool("scene_view"))
                {
                    var sv = SceneView.lastActiveSceneView ?? throw new ToolError("No Scene view is open.");
                    var cam = TempCamera(cleanup, skybox);
                    cam.CopyFrom(sv.camera);
                    cam.targetTexture = null;
                    if (!skybox) { cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Background; }
                    result.Image(RenderCamera(cam, size, size));
                    return result.Text("Rendered from the Scene view's camera.");
                }

                // Auto-framed views of a target.
                var views = a.StrList("views");
                if (views.Count == 0) views.Add("iso");
                foreach (var v in views)
                    if (!ViewDirs.ContainsKey(v)) throw new ToolError($"Unknown view '{v}'. Use: {string.Join(", ", ViewDirs.Keys)}.");

                GameObject root = null;
                bool isolate = a.Bool("isolate");
                if (a.Has("target"))
                {
                    var t = a.Str("target");
                    if (Targets.IsAssetPath(t))
                    {
                        var asset = AssetDatabase.LoadMainAssetAtPath(t) as GameObject
                                    ?? throw new ToolError($"{t} is not a prefab or model; only GameObject assets can be previewed.");
                        root = (GameObject)UnityEngine.Object.Instantiate(asset, new Vector3(0, -10000, 0), Quaternion.identity);
                        root.hideFlags = HideFlags.HideAndDontSave;
                        cleanup.Add(root);
                        isolate = true;
                    }
                    else root = Targets.FindGameObject(t);
                }
                var renderers = root != null
                    ? root.GetComponentsInChildren<Renderer>()
                    : Targets.Roots().SelectMany(r => r.GetComponentsInChildren<Renderer>()).ToArray();
                renderers = renderers.Where(r => r.enabled && r.gameObject.activeInHierarchy && !(r is ParticleSystemRenderer)).ToArray();
                if (renderers.Length == 0) throw new ToolError("Nothing to frame: no enabled renderers" + (root ? $" under '{root.name}'." : " in the scene."));

                var bounds = renderers[0].bounds;
                foreach (var r in renderers.Skip(1)) bounds.Encapsulate(r.bounds);
                float radius = Mathf.Max(bounds.extents.magnitude, 0.01f);

                if (isolate && root != null)
                    foreach (var tr in root.GetComponentsInChildren<Transform>(true))
                    {
                        restoreLayers.Add((tr.gameObject, tr.gameObject.layer));
                        tr.gameObject.layer = IsolateLayer;
                    }

                var camera = TempCamera(cleanup, skybox);
                if (isolate && root != null) camera.cullingMask = 1 << IsolateLayer;
                foreach (var v in views)
                {
                    var dir = ViewDirs[v].normalized;
                    bool persp = v.StartsWith("iso");
                    camera.orthographic = !persp;
                    camera.fieldOfView = 30f;
                    float dist = persp ? radius / Mathf.Sin(camera.fieldOfView * 0.5f * Mathf.Deg2Rad) * 1.08f : radius * 3f;
                    camera.orthographicSize = radius * 1.05f;
                    camera.transform.position = bounds.center + dir * dist;
                    var up = Mathf.Abs(Vector3.Dot(dir, Vector3.up)) > 0.99f ? (dir.y > 0 ? Vector3.forward : Vector3.back) : Vector3.up;
                    camera.transform.rotation = Quaternion.LookRotation(-dir, up);
                    camera.nearClipPlane = Mathf.Max(0.01f, dist - radius * 2f);
                    camera.farClipPlane = dist + radius * 2f;
                    result.Image(RenderCamera(camera, size, size));
                }
                return result.Text($"Views: {string.Join(", ", views)}; framed {(root ? "'" + root.name + "'" : "the scene")} " +
                                   $"(bounds centre {Fmt(bounds.center)}, size {Fmt(bounds.size)}, {renderers.Length} renderers" +
                                   (isolate && root ? ", isolated)" : ")"));
            }
            finally
            {
                foreach (var (go, layer) in restoreLayers) if (go) go.layer = layer;
                foreach (var o in cleanup) if (o) UnityEngine.Object.DestroyImmediate(o);
            }
        }

        static readonly Color Background = new Color(0.32f, 0.33f, 0.35f, 1f);

        static string Fmt(Vector3 v) => $"[{McpTools.F(v.x)}, {McpTools.F(v.y)}, {McpTools.F(v.z)}]";

        static Camera TempCamera(List<UnityEngine.Object> cleanup, bool skybox)
        {
            var go = new GameObject("MCP Preview Camera") { hideFlags = HideFlags.HideAndDontSave };
            cleanup.Add(go);
            var cam = go.AddComponent<Camera>();
            cam.enabled = false;
            cam.clearFlags = skybox ? CameraClearFlags.Skybox : CameraClearFlags.SolidColor;
            cam.backgroundColor = Background;
            cam.allowMSAA = true;
            return cam;
        }

        static void EnsureLight(List<UnityEngine.Object> cleanup)
        {
            bool any = Targets.Roots().SelectMany(r => r.GetComponentsInChildren<Light>()).Any(l => l.isActiveAndEnabled);
            if (any) return;
            var go = new GameObject("MCP Preview Light") { hideFlags = HideFlags.HideAndDontSave };
            cleanup.Add(go);
            var light = go.AddComponent<Light>();
            light.type = LightType.Directional;
            light.intensity = 1.1f;
            go.transform.rotation = Quaternion.Euler(50f, -30f, 0f);
        }

        /// <summary>Render a camera into a PNG. Uses SRP render requests when a pipeline is active.</summary>
        public static byte[] RenderCamera(Camera cam, int width, int height)
        {
            var desc = new RenderTextureDescriptor(width, height, RenderTextureFormat.ARGB32, 24)
            {
                sRGB = QualitySettings.activeColorSpace == ColorSpace.Linear, msaaSamples = 4,
            };
            var rt = RenderTexture.GetTemporary(desc);
            var oldTarget = cam.targetTexture;
            var oldActive = RenderTexture.active;
            var tex = new Texture2D(width, height, TextureFormat.RGB24, false);
            try
            {
                bool rendered = false;
                if (GraphicsSettings.currentRenderPipeline != null)
                {
                    var request = new RenderPipeline.StandardRequest { destination = rt };
                    if (RenderPipeline.SupportsRenderRequest(cam, request))
                    {
                        RenderPipeline.SubmitRenderRequest(cam, request);
                        rendered = true;
                    }
                }
                if (!rendered)
                {
                    cam.targetTexture = rt;
                    cam.Render();
                }
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                tex.Apply();
                return tex.EncodeToPNG();
            }
            finally
            {
                cam.targetTexture = oldTarget;
                RenderTexture.active = oldActive;
                RenderTexture.ReleaseTemporary(rt);
                UnityEngine.Object.DestroyImmediate(tex);
            }
        }

        // ---------- play mode ----------

        // Words agents use for play_mode actions, mapped to the real ones.
        static string NormalizeAction(string action)
        {
            var x = (action ?? "").Trim().ToLowerInvariant();
            switch (x)
            {
                case "start": case "play": case "run": return "enter";
                case "stop": case "end": case "quit": return "exit";
                case "state": case "get": case "info": return "status";
                case "unpause": case "continue": return "resume";
                default: return x;
            }
        }

        static object PlayMode(Args a)
        {
            string State() => EditorApplication.isPlaying
                ? (EditorApplication.isPaused ? "playing (paused)" : "playing")
                : (EditorApplication.isPlayingOrWillChangePlaymode ? "entering play mode" : "edit mode");
            switch (NormalizeAction(a.Str("action")))
            {
                case "status": return State();
                case "pause": EditorApplication.isPaused = true; return State();
                case "resume": EditorApplication.isPaused = false; return State();
                case "step": EditorApplication.Step(); return State();
                case "enter":
                    if (EditorApplication.isPlaying) return "Already " + State() + ".";
                    if (EditorApplication.isCompiling) throw new ToolError("Scripts are compiling; try again when done.");
                    EditorApplication.isPlaying = true;
                    return new Pending
                    {
                        TimeoutSeconds = 120,
                        OnReload = "Entering play mode (scripts are reloading). Poll get_app_info until is_playing is true.",
                        Poll = () => EditorApplication.isPlaying ? "Entered play mode." : null,
                    };
                case "exit":
                    if (!EditorApplication.isPlaying) return "Already in edit mode.";
                    EditorApplication.isPlaying = false;
                    return new Pending
                    {
                        TimeoutSeconds = 120,
                        OnReload = "Exiting play mode (scripts are reloading).",
                        Poll = () => !EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode ? "Back in edit mode." : null,
                    };
                default: throw new ToolError("action must be enter (or start, play), exit (or stop), pause, resume, step or status.");
            }
        }

        // ---------- capture_game ----------

        static object CaptureGame(Args a)
        {
            int max = Mathf.Clamp(a.Int("max_size", 1024), 64, 4096);
            if (!EditorApplication.isPlaying)
            {
                var cam = Camera.main ?? throw new ToolError("Not playing and no camera tagged MainCamera.");
                int w = max, h = Mathf.RoundToInt(max / Mathf.Max(0.1f, cam.aspect));
                if (h > max) { h = max; w = Mathf.RoundToInt(max * cam.aspect); }
                return new ToolResult().Image(RenderCamera(cam, w, h)).Text($"Edit mode: rendered {cam.name} ({w}x{h}).");
            }
            // Read the Game view's own render target (what the player sees, including overlay UI)
            // a few updates after asking it to repaint. ScreenCapture only works at end of frame
            // inside the player loop, which editor updates are not.
            var gameViewType = Type.GetType("UnityEditor.GameView,UnityEditor");
            var view = gameViewType == null ? null : Resources.FindObjectsOfTypeAll(gameViewType).OfType<EditorWindow>().FirstOrDefault();
            if (view == null) throw new ToolError("No Game view is open.");
            view.Repaint();
            int frames = 0;
            return new Pending
            {
                TimeoutSeconds = 30,
                Poll = () =>
                {
                    if (++frames < 3) return null;
                    var rt = GameViewTexture(view);
                    if (rt == null || !rt.IsCreated())
                        return frames < 60 ? null : ToolResult.Error("The Game view has no rendered image yet; is it visible?");
                    return new ToolResult().Image(ReadAndScale(rt, max)).Text($"Game view {rt.width}x{rt.height}.");
                },
            };
        }

        static RenderTexture GameViewTexture(EditorWindow view)
        {
            const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            foreach (var name in new[] { "m_TargetTexture", "m_RenderTexture" })
                for (var t = view.GetType(); t != null && t != typeof(EditorWindow); t = t.BaseType)
                    if (t.GetField(name, F)?.GetValue(view) is RenderTexture rt && rt) return rt;
            return null;
        }

        static byte[] ReadAndScale(RenderTexture src, int max)
        {
            float k = Mathf.Min(1f, (float)max / Mathf.Max(src.width, src.height));
            int w = Mathf.Max(1, Mathf.RoundToInt(src.width * k)), h = Mathf.Max(1, Mathf.RoundToInt(src.height * k));
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            var prev = RenderTexture.active;
            // The Game view stores its image top-down on Metal/D3D/Vulkan; flip it upright.
            if (SystemInfo.graphicsUVStartsAtTop) Graphics.Blit(src, rt, new Vector2(1f, -1f), new Vector2(0f, 1f));
            else Graphics.Blit(src, rt);
            RenderTexture.active = rt;
            var dst = new Texture2D(w, h, TextureFormat.RGB24, false);
            dst.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            dst.Apply();
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(rt);
            try { return dst.EncodeToPNG(); } finally { UnityEngine.Object.DestroyImmediate(dst); }
        }
    }
}
