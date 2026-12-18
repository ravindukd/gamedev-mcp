// Library/UnityMcp/server.json: where this editor's MCP server listens, so clients
// (unity/proxy/unity_mcp_proxy.py) can find the editor for a project when several
// editors run at once (worktrees). Kept through domain reloads, removed on stop.
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace UnityMcp
{
    public static class ServerFile
    {
        public static string Path =>
            System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Application.dataPath) ?? ".", "Library", "UnityMcp", "server.json");

        public static void Write(int port)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path));
                var data = new Dictionary<string, object>
                {
                    ["port"] = port,
                    ["url"] = $"http://127.0.0.1:{port}/mcp",
                    ["pid"] = System.Diagnostics.Process.GetCurrentProcess().Id,
                    ["project"] = System.IO.Path.GetDirectoryName(Application.dataPath),
                    ["batch_mode"] = Application.isBatchMode,
                    ["unity_version"] = Application.unityVersion,
                    ["started_utc"] = DateTime.UtcNow.ToString("o"),
                };
                var tmp = Path + ".tmp";
                File.WriteAllText(tmp, Json.Serialize(data, pretty: true));
                File.Copy(tmp, Path, true);
                File.Delete(tmp);
            }
            catch (Exception e) { Debug.LogWarning("[Unity MCP] Could not write " + Path + ": " + e.Message); }
        }

        public static void Delete()
        {
            try { if (File.Exists(Path)) File.Delete(Path); }
            catch (Exception) { /* ignore */ }
        }
    }
}
