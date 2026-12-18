// Records the last script compilation's errors in SessionState so they survive
// the domain reload and can be reported by refresh_assets / get_app_info.
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Compilation;

namespace UnityMcp
{
    [InitializeOnLoad]
    static class CompileWatcher
    {
        const string ErrorsKey = "UnityMcp.CompileErrors";
        const string StampKey = "UnityMcp.CompileStamp";
        const string StartedKey = "UnityMcp.CompileStarted";
        static readonly List<string> current = new List<string>();

        static CompileWatcher()
        {
            CompilationPipeline.compilationStarted += _ =>
            {
                current.Clear();
                SessionState.SetInt(StartedKey, SessionState.GetInt(StartedKey, 0) + 1);
            };
            CompilationPipeline.assemblyCompilationFinished += (asm, messages) =>
                current.AddRange(messages.Where(m => m.type == CompilerMessageType.Error)
                    .Select(m => m.message));
            CompilationPipeline.compilationFinished += _ =>
            {
                SessionState.SetString(ErrorsKey, string.Join("\n", current.Distinct().Take(50)));
                SessionState.SetInt(StampKey, SessionState.GetInt(StampKey, 0) + 1);
            };
        }

        /// <summary>Increments after every finished compilation (persists across reloads).</summary>
        public static int Stamp => SessionState.GetInt(StampKey, 0);

        /// <summary>True while a compilation has started but not finished.</summary>
        public static bool InFlight => SessionState.GetInt(StartedKey, 0) > Stamp;

        public static string LastErrors => SessionState.GetString(ErrorsKey, "");
    }
}
