// run_tests and get_test_results, through the Unity Test Framework's TestRunnerApi.
// This assembly only compiles when com.unity.test-framework is installed (versionDefines).
//
// Results are written to Library/UnityMcp/test-results.json when a run finishes, by
// callbacks registered again after every domain reload ([InitializeOnLoad]). That is what
// lets a PlayMode run, which reloads the domain, still report back: run_tests returns early
// on the reload and get_test_results reads the file.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;

namespace UnityMcp
{
    [InitializeOnLoad]
    static class TestTools
    {
        const string RunIdKey = "UnityMcp.TestRunId";
        const int MaxFailures = 30;
        const double StartTimeoutS = 60;
        static readonly string ResultsPath =
            Path.Combine(Path.GetDirectoryName(Application.dataPath) ?? ".", "Library", "UnityMcp", "test-results.json");

        static TestTools()
        {
            ScriptableObject.CreateInstance<TestRunnerApi>().RegisterCallbacks(new Callbacks());
        }

        [McpToolRegistrar]
        static void Register()
        {
            McpTools.Register("run_tests",
                "Run Unity Test Framework tests (EditMode or PlayMode) and wait for the result: pass/fail/skip counts, " +
                "duration and each failing test with its message and stack. filter is a regex on full test names " +
                "(e.g. 'MyGame.Tests.Drive'). PlayMode reloads scripts: the call then returns early and " +
                "get_test_results gives the result when the run ends.",
                @"{""mode"": {""type"": ""string"", ""enum"": [""EditMode"", ""PlayMode""], ""description"": ""Default EditMode.""},
                   ""filter"": {""type"": ""string"", ""description"": ""Regex on full test names (namespace.class.method).""},
                   ""tests"": {""type"": ""array"", ""items"": {""type"": ""string""}, ""description"": ""Exact full test names.""},
                   ""categories"": {""type"": ""array"", ""items"": {""type"": ""string""}},
                   ""assemblies"": {""type"": ""array"", ""items"": {""type"": ""string""}, ""description"": ""Test assembly names, e.g. ['MyGame.Tests.EditMode'].""},
                   ""save_scenes"": {""type"": ""boolean"", ""description"": ""Save modified open scenes first (default false: refuse, since the Test Runner would prompt).""},
                   ""timeout_s"": {""type"": ""integer"", ""description"": ""Stop waiting after this many seconds (default 540); the run continues.""}}",
                null, RunTests);

            McpTools.Register("get_test_results",
                "Result of the last run_tests run (also one that went through a PlayMode domain reload): status " +
                "running (queued), started or finished, counts, duration and failing tests.",
                @"{""all"": {""type"": ""boolean"", ""description"": ""List every test, not only failures (default false).""}}",
                null, a => ReadResults(a.Bool("all")) ?? "No test run recorded yet; call run_tests.");
        }

        static object RunTests(Args a)
        {
            if (EditorApplication.isCompiling) throw new ToolError("Scripts are compiling; try again when done.");
            if (EditorApplication.isPlaying) throw new ToolError("Exit Play mode first (play_mode exit).");
            // The Test Runner asks to save modified scenes; nobody can answer that in batch mode or
            // through MCP, and the run then never starts. Deal with them first.
            var dirty = Enumerable.Range(0, EditorSceneManager.sceneCount).Select(EditorSceneManager.GetSceneAt)
                .Where(sc => sc.isDirty).ToList();
            if (dirty.Count > 0)
            {
                if (!a.Bool("save_scenes"))
                    throw new ToolError("Open scene(s) have unsaved changes (" +
                                        string.Join(", ", dirty.Select(d => string.IsNullOrEmpty(d.path) ? "untitled" : d.path)) +
                                        "). The Test Runner would prompt to save them. Save them (save_scene, or " +
                                        "save_scenes: true) or open another scene with discard first.");
                if (dirty.Any(d => string.IsNullOrEmpty(d.path)))
                    throw new ToolError("An untitled scene has changes; save it with save_scene {path} or open another scene with discard.");
                if (!EditorSceneManager.SaveScenes(dirty.ToArray()))
                    throw new ToolError("Saving the modified scenes failed.");
            }
            var modeName = a.Str("mode", "EditMode");
            TestMode mode;
            if (string.Equals(modeName, "EditMode", StringComparison.OrdinalIgnoreCase) || modeName.Equals("edit", StringComparison.OrdinalIgnoreCase))
                mode = TestMode.EditMode;
            else if (string.Equals(modeName, "PlayMode", StringComparison.OrdinalIgnoreCase) || modeName.Equals("play", StringComparison.OrdinalIgnoreCase))
                mode = TestMode.PlayMode;
            else throw new ToolError("mode must be EditMode or PlayMode.");

            var filter = new Filter { testMode = mode };
            var regex = a.Str("filter");
            if (!string.IsNullOrEmpty(regex)) filter.groupNames = new[] { regex };
            var names = a.StrList("tests");
            if (names.Count > 0) filter.testNames = names.ToArray();
            var cats = a.StrList("categories");
            if (cats.Count > 0) filter.categoryNames = cats.ToArray();
            var asms = a.StrList("assemblies");
            if (asms.Count > 0) filter.assemblyNames = asms.ToArray();

            var runId = Guid.NewGuid().ToString("N");
            SessionState.SetString(RunIdKey, runId);
            WriteJson(new Dictionary<string, object>
            {
                ["status"] = "running", ["run_id"] = runId, ["mode"] = mode.ToString(),
                ["started_utc"] = DateTime.UtcNow.ToString("o"),
            });
            ScriptableObject.CreateInstance<TestRunnerApi>().Execute(new ExecutionSettings(filter));

            double timeout = Math.Max(5, a.Int("timeout_s", 540));
            double start = EditorApplication.timeSinceStartup;
            return new Pending
            {
                TimeoutSeconds = timeout + 60,
                OnReload = $"{mode} tests are running and Unity is reloading scripts. Call get_test_results " +
                           "in a few seconds; it shows status running until the run ends.",
                Poll = () =>
                {
                    var r = ReadRaw();
                    bool mine = r != null && r.TryGetValue("run_id", out var id) && id as string == runId;
                    var status = mine && r.TryGetValue("status", out var st) ? st as string : null;
                    if (status == "finished") return ReadResults(false);
                    if (status == "running" && EditorApplication.timeSinceStartup - start > StartTimeoutS)
                        throw new ToolError($"The Test Runner did not start within {StartTimeoutS:0} s (check " +
                                            "get_console_logs: a prompt, another run, or no tests matched).");
                    if (EditorApplication.timeSinceStartup - start > timeout)
                        return $"Tests still running after {timeout:0} s; call get_test_results later.";
                    return null;
                },
            };
        }

        // ---------- results file ----------

        static Dictionary<string, object> ReadRaw()
        {
            try { return File.Exists(ResultsPath) ? Json.ParseObject(File.ReadAllText(ResultsPath)) : null; }
            catch (Exception) { return null; }
        }

        static object ReadResults(bool all)
        {
            var r = ReadRaw();
            if (r == null) return null;
            if (!all && r.TryGetValue("tests", out var t) && t is List<object> list)
                r["tests"] = list.Cast<Dictionary<string, object>>()
                    .Where(x => x.TryGetValue("result", out var res) && res as string == "Failed")
                    .Take(MaxFailures).Cast<object>().ToList();
            if (!all && r.ContainsKey("tests")) { r["failures"] = r["tests"]; r.Remove("tests"); }
            return r;
        }

        static void WriteJson(Dictionary<string, object> data)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ResultsPath));
            File.WriteAllText(ResultsPath, Json.Serialize(data, pretty: true));
        }

        sealed class Callbacks : ICallbacks
        {
            public void RunStarted(ITestAdaptor testsToRun)
            {
                var prev = ReadRaw();
                if (prev == null || !(prev.TryGetValue("status", out var st) && st as string == "running")) return;
                prev["status"] = "started";
                prev["test_count"] = testsToRun.TestCaseCount;
                WriteJson(prev);
            }
            public void TestStarted(ITestAdaptor test) { }
            public void TestFinished(ITestResultAdaptor result) { }

            public void RunFinished(ITestResultAdaptor result)
            {
                var leaves = new List<ITestResultAdaptor>();
                Collect(result, leaves);
                var tests = leaves.Select(l => (object)new Dictionary<string, object>
                {
                    ["name"] = l.Test.FullName,
                    ["result"] = l.TestStatus.ToString(),
                    ["duration_s"] = Math.Round(l.Duration, 3),
                    ["message"] = string.IsNullOrEmpty(l.Message) ? null : l.Message.Trim(),
                    ["stack"] = l.TestStatus == TestStatus.Failed ? FirstLines(l.StackTrace, 8) : null,
                }).ToList();
                var prev = ReadRaw();
                WriteJson(new Dictionary<string, object>
                {
                    ["status"] = "finished",
                    ["run_id"] = SessionState.GetString(RunIdKey, prev != null && prev.TryGetValue("run_id", out var id) ? id as string : ""),
                    ["mode"] = prev != null && prev.TryGetValue("mode", out var m) ? m : null,
                    ["result"] = result.TestStatus.ToString(),
                    ["passed"] = result.PassCount,
                    ["failed"] = result.FailCount,
                    ["skipped"] = result.SkipCount,
                    ["inconclusive"] = result.InconclusiveCount,
                    ["duration_s"] = Math.Round(result.Duration, 2),
                    ["finished_utc"] = DateTime.UtcNow.ToString("o"),
                    ["tests"] = tests,
                });
            }

            static void Collect(ITestResultAdaptor r, List<ITestResultAdaptor> into)
            {
                if (!r.HasChildren) { if (!r.Test.IsSuite) into.Add(r); return; }
                foreach (var c in r.Children) Collect(c, into);
            }

            static string FirstLines(string s, int n) =>
                string.IsNullOrEmpty(s) ? null : string.Join("\n", s.Split('\n').Take(n)).TrimEnd();
        }
    }
}
