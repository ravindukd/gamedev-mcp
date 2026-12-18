// Headless server for agent batch jobs:
//   Unity -batchmode -projectPath <project> -executeMethod UnityMcp.Batch.Serve [-mcpPort 9104] -logFile -
// Leave out -quit (the editor keeps running and serving) and -nographics if you need render_preview.
// Stop it with the quit_editor tool, Ctrl+C or SIGTERM.
using System;
using UnityEditor;
using UnityEngine;

namespace UnityMcp
{
    public static class Batch
    {
        internal const string ServeKey = "UnityMcp.BatchServe";
        internal const string PortKey = "UnityMcp.BatchPort";

        public static void Serve()
        {
            int port = 0; // 0: 9104 or the next free port (see McpServer.Start)
            var args = Environment.GetCommandLineArgs();
            int i = Array.IndexOf(args, "-mcpPort");
            if (i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out var p)) port = p;

            // SessionState survives domain reloads, so McpServer restarts itself after compiles.
            SessionState.SetBool(ServeKey, true);
            if (!McpServer.Start(port))
            {
                Debug.LogError($"[Unity MCP] Batch server could not bind a port ({(port > 0 ? port.ToString() : "9104-9119")}); exiting.");
                EditorApplication.Exit(1);
                return;
            }
            SessionState.SetInt(PortKey, McpServer.Port);
            Debug.Log($"[Unity MCP] Batch mode: serving {Application.dataPath} until quit_editor, Ctrl+C or SIGTERM.");
        }
    }
}
