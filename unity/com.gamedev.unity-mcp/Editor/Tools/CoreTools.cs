// get_app_info and execute_csharp.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace UnityMcp
{
    static class CoreTools
    {
        public static void Register()
        {
            McpTools.Register("get_app_info",
                "Unity version, project path, platform, play/pause/compile state, render pipeline, active scene, " +
                "batch mode and bridge port, plus main_thread (responsive, busy reason, running tool). Answers " +
                "even while Unity is busy, from a snapshot at most 0.5 s old. Call first to see what you are driving.",
                null, null, _ =>
                {
                    var info = AppInfo();
                    info["main_thread"] = McpServer.MainThreadStatus();
                    return info;
                });

            McpTools.Register("execute_csharp",
                "Run C# in the editor (Roslyn scripting, main thread). Imports System, System.IO, System.Linq, " +
                "System.Collections.Generic, UnityEngine, UnityEngine.SceneManagement, UnityEditor, " +
                "UnityEditor.SceneManagement; project and package assemblies are referenced. REPL style: variables, " +
                "methods and classes persist between calls until reset or a domain reload. A trailing expression " +
                "without ';' is returned as the result. Debug.Log and Console output are captured. Compile errors " +
                "and exceptions come back as isError. Code cannot be interrupted, so avoid long loops; use " +
                "Undo.RegisterCreatedObjectUndo for undoable edits and EditorSceneManager.MarkSceneDirty after changes.",
                @"{""code"": {""type"": ""string"", ""description"": ""C# statements; end with an expression (no ';') to return it.""},
                   ""imports"": {""type"": ""array"", ""items"": {""type"": ""string""}, ""description"": ""Extra namespaces to import, e.g. [\""UnityEngine.Rendering\""].""},
                   ""reset"": {""type"": ""boolean"", ""description"": ""Discard persisted variables before running (default false).""},
                   ""max_chars"": {""type"": ""integer"", ""description"": ""Truncate output to this many characters (default 20000).""}}",
                new[] { "code" }, ExecuteCSharp);

            McpTools.Register("get_job",
                "Result of a long call that was handed off as a job (any call still running after 45 s replies with a " +
                "job id instead of timing out). Answers while Unity is busy. wait_s waits up to 50 s for the job to " +
                "finish. Without id, lists recent jobs.",
                @"{""id"": {""type"": ""integer"", ""description"": ""Job id from the hand-off message.""},
                   ""wait_s"": {""type"": ""integer"", ""description"": ""Wait up to this many seconds (max 50) for it to finish (default 0).""}}",
                null, _ => throw new ToolError("get_job is answered by the server thread; this path should not run."));

            McpTools.Register("quit_editor",
                "Exit Unity. Meant for the headless batch server (UnityMcp.Batch.Serve); an interactive editor " +
                "needs force and loses unsaved changes.",
                @"{""exit_code"": {""type"": ""integer"", ""description"": ""Process exit code (default 0).""},
                   ""force"": {""type"": ""boolean"", ""description"": ""Allow closing an interactive editor.""}}",
                null, QuitEditor);
        }

        static object QuitEditor(Args a)
        {
            if (!Application.isBatchMode && !a.Bool("force"))
                throw new ToolError("This is an interactive editor; pass force to close it (unsaved changes are lost).");
            int code = a.Int("exit_code", 0);
            // Exit on the next editor update, after this response is sent. (delayCall is not
            // reliable here: it was seen not to fire in an idle, unfocused editor.)
            int frames = 0;
            EditorApplication.CallbackFunction exit = null;
            exit = () => { if (++frames < 3) return; EditorApplication.update -= exit; EditorApplication.Exit(code); };
            EditorApplication.update += exit;
            return "Quitting Unity" + (Application.isBatchMode ? " (batch server)." : ".");
        }

        static object ExecuteCSharp(Args a)
        {
            var code = a.Str("code");
            if (string.IsNullOrWhiteSpace(code)) throw new ToolError("code is empty.");
            if (a.Bool("reset")) CSharpRunner.Reset();
            int maxChars = Math.Max(200, a.Int("max_chars", 20000));

            var output = new StringBuilder();
            Application.LogCallback onLog = (msg, trace, type) =>
            {
                var prefix = type == LogType.Log ? "" : "[" + type + "] ";
                output.Append(prefix).Append(msg).Append('\n');
                if (type == LogType.Exception || type == LogType.Error)
                    output.Append(UserFrames(trace));
            };
            var oldOut = Console.Out;
            var writer = new StringWriter(output);
            CSharpRunner.Outcome outcome;
            Application.logMessageReceived += onLog;
            Console.SetOut(writer);
            try { outcome = CSharpRunner.Run(code, a.StrList("imports")); }
            finally
            {
                Console.SetOut(oldOut);
                Application.logMessageReceived -= onLog;
            }

            if (outcome.CompileErrors != null)
                return ToolResult.Error("Compile error(s):\n" + outcome.CompileErrors + NamespaceHints(outcome.CompileErrors));

            var text = new StringBuilder(output.ToString());
            if (outcome.RuntimeError != null)
            {
                text.Append(outcome.RuntimeError.GetType().Name).Append(": ").Append(outcome.RuntimeError.Message).Append('\n');
                text.Append(UserFrames(outcome.RuntimeError.StackTrace));
                return ToolResult.Error(Truncate(text.ToString(), maxChars));
            }
            if (outcome.HasReturnValue) text.Append("result: ").Append(Describe.Value(outcome.ReturnValue));
            if (text.Length == 0) text.Append("OK (no output; end with an expression without ';' to return a value)");
            return Truncate(text.ToString().TrimEnd(), maxChars);
        }

        // Keep the snippet's own frames and the Unity/project frames, drop Roslyn plumbing.
        static string UserFrames(string trace)
        {
            if (string.IsNullOrEmpty(trace)) return "";
            var keep = trace.Split('\n')
                .Where(l => !l.Contains("Microsoft.CodeAnalysis.") && !l.Contains("System.Reflection.") &&
                            !l.Contains("(wrapper ") && !l.Contains("System.Runtime.CompilerServices.") &&
                            !l.Contains("<Initialize>") && !l.Contains("<Factory>") && !l.Contains("UnityEngine.Debug:") &&
                            !l.Contains("UnityMcp.") && !l.Contains("UnityEditor.EditorApplication:Internal_") &&
                            l.Trim().Length > 0)
                .Select(l => System.Text.RegularExpressions.Regex.Replace(l, @" \[0x[0-9a-f]+\] in <[0-9a-f]+>:0", ""))
                .Take(12);
            var joined = string.Join("\n", keep).TrimEnd();
            return joined.Length > 0 ? joined + "\n" : "";
        }

        // CS0246 / CS0103 on a project type usually means a missing using: name the namespace.
        static Dictionary<string, List<string>> typeIndex; // short name -> full names, per domain

        static string NamespaceHints(string errors)
        {
            var names = System.Text.RegularExpressions.Regex.Matches(errors ?? "",
                    @"(?:type or namespace name|The name) '([A-Za-z_][A-Za-z0-9_]*)'")
                .Cast<System.Text.RegularExpressions.Match>().Select(m => m.Groups[1].Value).Distinct().Take(5).ToList();
            if (names.Count == 0) return "";
            if (typeIndex == null)
            {
                typeIndex = new Dictionary<string, List<string>>();
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.IsDynamic) continue;
                    Type[] types;
                    try { types = asm.GetTypes(); }
                    catch (System.Reflection.ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                    catch (Exception) { continue; }
                    foreach (var t in types)
                    {
                        if (t.IsNested || !t.IsPublic || string.IsNullOrEmpty(t.Namespace)) continue;
                        var shortName = t.Name.Split('`')[0];
                        if (!typeIndex.TryGetValue(shortName, out var list)) typeIndex[shortName] = list = new List<string>();
                        if (!list.Contains(t.FullName)) list.Add(t.FullName);
                    }
                }
            }
            var hints = new List<string>();
            var imports = new List<string>();
            foreach (var n in names)
            {
                if (!typeIndex.TryGetValue(n, out var full)) continue;
                var shown = full.Take(3).ToList();
                hints.Add($"{n} is {string.Join(" or ", shown)}");
                imports.AddRange(shown.Select(f => f.Substring(0, f.LastIndexOf('.'))));
            }
            if (hints.Count == 0) return "";
            return "\nHint: " + string.Join("; ", hints) + ". Pass imports: [" +
                   string.Join(", ", imports.Distinct().Select(i => "\"" + i + "\"")) + "] or use the full name.";
        }

        static string Truncate(string s, int max) =>
            s.Length <= max ? s : s.Substring(0, max) + $"\n... [truncated {s.Length - max} chars]";

        internal static Dictionary<string, object> AppInfo()
        {
            var rp = GraphicsSettings.currentRenderPipeline;
            var scene = EditorSceneManager.GetActiveScene();
            return new Dictionary<string, object>
            {
                ["unity_version"] = Application.unityVersion,
                ["project_path"] = System.IO.Path.GetDirectoryName(Application.dataPath),
                ["product_name"] = PlayerSettings.productName,
                ["build_target"] = EditorUserBuildSettings.activeBuildTarget.ToString(),
                ["platform"] = Application.platform.ToString(),
                ["batch_mode"] = Application.isBatchMode,
                ["is_playing"] = EditorApplication.isPlaying,
                ["is_paused"] = EditorApplication.isPaused,
                ["is_compiling"] = EditorApplication.isCompiling,
                ["is_updating"] = EditorApplication.isUpdating,
                ["compile_errors"] = CompileWatcher.LastErrors.Length > 0 ? CompileWatcher.LastErrors : null,
                ["render_pipeline"] = rp == null ? "Built-in" : rp.GetType().Name + " (" + AssetDatabase.GetAssetPath(rp) + ")",
                ["color_space"] = PlayerSettings.colorSpace.ToString(),
                ["graphics_api"] = SystemInfo.graphicsDeviceType.ToString(),
                ["active_scene"] = string.IsNullOrEmpty(scene.path) ? "(unsaved) " + scene.name : scene.path,
                ["scene_dirty"] = scene.isDirty,
                ["mcp_port"] = McpServer.Port,
                ["bridge_version"] = McpProtocol.ServerVersion,
            };
        }
    }
}
