// JSON-RPC / MCP method handling. Runs on Unity's main thread.
using System.Collections.Generic;

namespace UnityMcp
{
    public static class McpProtocol
    {
        public const string ServerName = "unity-mcp-server";
        public const string ServerVersion = "1.0.0";
        static readonly string[] Supported = { "2025-06-18", "2025-03-26", "2024-11-05" };

        public const string Instructions =
            "Unity MCP: build and inspect scenes, prefabs and assets in a live Unity Editor. " +
            "Work in a loop: execute_csharp (UnityEngine + UnityEditor, return a value) or the asset tools " +
            "to build, get_scene_info / get_object_info / get_console_logs to check, render_preview to look. " +
            "Unity is Y-up, left-handed, metres. After writing .cs files call refresh_assets, which waits for " +
            "the compile; a domain reload drops the connection for a few seconds, so retry. " +
            "Use AssetDatabase paths (Assets/...) and save scenes with save_scene.";

        public static Dictionary<string, object> Error(object id, int code, string message) =>
            new Dictionary<string, object>
            {
                ["jsonrpc"] = "2.0", ["id"] = id,
                ["error"] = new Dictionary<string, object> { ["code"] = code, ["message"] = message },
            };

        public static Dictionary<string, object> Result(object id, object result) =>
            new Dictionary<string, object> { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

        /// <summary>Returns the response, or null with <paramref name="pending"/> set for async tools.</summary>
        public static Dictionary<string, object> Handle(Dictionary<string, object> payload, out Pending pending)
        {
            pending = null;
            payload.TryGetValue("id", out var id);
            var method = payload.TryGetValue("method", out var m) ? m as string ?? "" : "";
            var prms = payload.TryGetValue("params", out var p) ? p as Dictionary<string, object> : null;
            prms = prms ?? new Dictionary<string, object>();

            switch (method)
            {
                case "initialize":
                {
                    var requested = prms.TryGetValue("protocolVersion", out var v) ? v as string : null;
                    var version = System.Array.IndexOf(Supported, requested) >= 0 ? requested : Supported[0];
                    return Result(id, new Dictionary<string, object>
                    {
                        ["protocolVersion"] = version,
                        ["capabilities"] = new Dictionary<string, object>
                        {
                            ["tools"] = new Dictionary<string, object> { ["listChanged"] = false },
                        },
                        ["serverInfo"] = new Dictionary<string, object> { ["name"] = ServerName, ["version"] = ServerVersion },
                        ["instructions"] = Instructions,
                    });
                }
                case "ping":
                    return Result(id, new Dictionary<string, object>());
                case "tools/list":
                    return Result(id, new Dictionary<string, object> { ["tools"] = McpTools.Definitions() });
                case "tools/call":
                {
                    var name = prms.TryGetValue("name", out var n) ? n as string : null;
                    prms.TryGetValue("arguments", out var args);
                    try
                    {
                        var value = McpTools.Call(name, args);
                        if (value is Pending pend) { pending = pend; return null; }
                        return Result(id, ((ToolResult)value).ToJson());
                    }
                    catch (ToolError e) { return Result(id, ToolResult.Error(e.Message).ToJson()); }
                    catch (JsonException e) { return Result(id, ToolResult.Error(e.Message).ToJson()); }
                    catch (System.Exception e) { return Result(id, ToolResult.Error(e.ToString()).ToJson()); }
                }
                default:
                    return Error(id, -32601, "Method not found: " + method);
            }
        }
    }
}
