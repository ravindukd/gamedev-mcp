// Runs C# snippets in the editor with the Roslyn scripting API that ships with
// Unity's Mono (MonoBleedingEdge/lib/mono/4.5). Bound by reflection so the
// package needs no DLLs. Script state persists between calls (REPL style) until
// reset or the next domain reload.
#pragma warning disable UAC0005, UAC0007, UAC0020 // Mono-era assembly APIs; replacements are newer than Unity 6.0
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using UnityEditor;

namespace UnityMcp
{
    static class CSharpRunner
    {
        public static readonly string[] DefaultImports =
        {
            "System", "System.IO", "System.Linq", "System.Text", "System.Collections", "System.Collections.Generic",
            "UnityEngine", "UnityEngine.SceneManagement", "UnityEditor", "UnityEditor.SceneManagement",
        };

        static bool loaded;
        static Type scriptOptionsType, csharpScriptType, compilationErrorType;
        static MethodInfo create, withReferences, withImports;
        static object assemblyLoader;   // InteractiveAssemblyLoader using the desktop (Assembly.Load) impl
        static object options;          // ScriptOptions
        static Type metadataReferenceType;
        static MethodInfo createFromFile;
        // One MetadataReference per assembly file for this domain. CreateFromFile reads the
        // image into memory and closes the file. ScriptOptions.WithReferences(Assembly[]) keeps
        // a handle per assembly instead, and those leak across domain reloads until Unity runs
        // out of usable file descriptors.
        static readonly Dictionary<string, object> referenceCache = new Dictionary<string, object>();
        static int optionsAssemblyCount; // rebuild options when new assemblies load
        static object state;            // ScriptState<object>

        public static string RoslynDir { get; private set; }

        static string FindRoslynDir()
        {
            var contents = EditorApplication.applicationContentsPath;
            var candidates = new[]
            {
                Path.Combine(contents, "Resources/Scripting/MonoBleedingEdge/lib/mono/4.5"), // macOS
                Path.Combine(contents, "MonoBleedingEdge/lib/mono/4.5"),                       // Windows/Linux
                Path.Combine(contents, "Scripting/MonoBleedingEdge/lib/mono/4.5"),
            };
            foreach (var c in candidates)
                if (File.Exists(Path.Combine(c, "Microsoft.CodeAnalysis.CSharp.Scripting.dll"))) return c;
            throw new ToolError("Roslyn scripting assemblies not found under " + contents +
                                " (looked for MonoBleedingEdge/lib/mono/4.5/Microsoft.CodeAnalysis.CSharp.Scripting.dll).");
        }

        static void EnsureLoaded()
        {
            if (loaded) return;
            RoslynDir = FindRoslynDir();
            AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
            {
                var name = new AssemblyName(e.Name).Name;
                if (!name.StartsWith("Microsoft.CodeAnalysis") && !name.StartsWith("System.")) return null;
                var path = Path.Combine(RoslynDir, name + ".dll");
                return File.Exists(path) ? Assembly.LoadFrom(path) : null;
            };
            var csScripting = Assembly.LoadFrom(Path.Combine(RoslynDir, "Microsoft.CodeAnalysis.CSharp.Scripting.dll"));
            var scripting = Assembly.LoadFrom(Path.Combine(RoslynDir, "Microsoft.CodeAnalysis.Scripting.dll"));

            csharpScriptType = csScripting.GetType("Microsoft.CodeAnalysis.CSharp.Scripting.CSharpScript", true);
            scriptOptionsType = scripting.GetType("Microsoft.CodeAnalysis.Scripting.ScriptOptions", true);
            compilationErrorType = scripting.GetType("Microsoft.CodeAnalysis.Scripting.CompilationErrorException", true);

            create = csharpScriptType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(m => m.Name == "Create" && !m.IsGenericMethod && m.GetParameters().Length == 4 &&
                            m.GetParameters()[0].ParameterType == typeof(string));
            assemblyLoader = MakeDesktopLoader(scripting);
            var codeAnalysis = Assembly.LoadFrom(Path.Combine(RoslynDir, "Microsoft.CodeAnalysis.dll"));
            metadataReferenceType = codeAnalysis.GetType("Microsoft.CodeAnalysis.MetadataReference", true);
            createFromFile = metadataReferenceType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(m => m.Name == "CreateFromFile" && m.GetParameters().Length == 3 &&
                            m.GetParameters()[0].ParameterType == typeof(string));
            var enumerableOfRefs = typeof(IEnumerable<>).MakeGenericType(metadataReferenceType);
            withReferences = scriptOptionsType.GetMethods()
                .First(m => m.Name == "WithReferences" && m.GetParameters().Length == 1 &&
                            m.GetParameters()[0].ParameterType == enumerableOfRefs);
            withImports = scriptOptionsType.GetMethods()
                .First(m => m.Name == "WithImports" && m.GetParameters().Length == 1 &&
                            m.GetParameters()[0].ParameterType == typeof(IEnumerable<string>));
            loaded = true;
        }

        // Roslyn picks its .NET Core loader when System.Runtime.Loader.AssemblyLoadContext
        // exists. Mono ships that type as a stub (LoadFromStream throws NotImplemented),
        // so swap in the desktop loader, which uses Assembly.Load(byte[]).
        static object MakeDesktopLoader(Assembly scripting)
        {
            var loaderType = scripting.GetType("Microsoft.CodeAnalysis.Scripting.Hosting.InteractiveAssemblyLoader", true);
            var desktopType = scripting.GetType("Microsoft.CodeAnalysis.Scripting.Hosting.DesktopAssemblyLoaderImpl", true);
            var loader = loaderType.GetConstructors().First(c => c.GetParameters().Length == 1).Invoke(new object[] { null });
            var field = loaderType.GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
                .FirstOrDefault(f => f.FieldType.Name == "AssemblyLoaderImpl")
                ?? throw new ToolError("Unsupported Roslyn version: InteractiveAssemblyLoader has no AssemblyLoaderImpl field.");
            var oldImpl = field.GetValue(loader);
            if (oldImpl == null || oldImpl.GetType() != desktopType)
            {
                var ctor = desktopType.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                    .First(c => c.GetParameters().Length == 1);
                field.SetValue(loader, ctor.Invoke(new[] { loader }));
                (oldImpl as IDisposable)?.Dispose();
            }
            return loader;
        }

        static Array MetadataReferences()
        {
            var paths = ReferenceAssemblies().Select(a => a.Location).ToList();
            var propsDefault = Activator.CreateInstance(createFromFile.GetParameters()[1].ParameterType);
            var refs = Array.CreateInstance(metadataReferenceType, paths.Count);
            for (int i = 0; i < paths.Count; i++)
            {
                if (!referenceCache.TryGetValue(paths[i], out var r))
                    referenceCache[paths[i]] = r = createFromFile.Invoke(null, new[] { paths[i], propsDefault, null });
                refs.SetValue(r, i);
            }
            return refs;
        }

        static List<Assembly> ReferenceAssemblies()
        {
            var seen = new HashSet<string>();
            var list = new List<Assembly>();
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.IsDynamic) continue;
                string loc;
                try { loc = a.Location; } catch { continue; }
                if (string.IsNullOrEmpty(loc) || !File.Exists(loc)) continue;
                var name = a.GetName().Name;
                if (name.StartsWith("Microsoft.CodeAnalysis")) continue; // Roslyn itself
                if (seen.Add(name)) list.Add(a);
            }
            return list;
        }

        static object Options()
        {
            int count = AppDomain.CurrentDomain.GetAssemblies().Length;
            if (options != null && count == optionsAssemblyCount) return options;
            var o = scriptOptionsType.GetProperty("Default").GetValue(null);
            o = withReferences.Invoke(o, new object[] { MetadataReferences() });
            o = withImports.Invoke(o, new object[] { DefaultImports.AsEnumerable() });
            optionsAssemblyCount = count;
            return options = o;
        }

        public static void Reset() => state = null;

        public sealed class Outcome
        {
            public object ReturnValue;
            public bool HasReturnValue;
            public string CompileErrors;   // non-null: did not compile
            public Exception RuntimeError; // non-null: threw
        }

        /// <summary>Compile and run on the calling (main) thread.</summary>
        public static Outcome Run(string code, IEnumerable<string> extraImports)
        {
            EnsureLoaded();
            var opts = Options();
            var extra = (extraImports ?? Enumerable.Empty<string>()).ToList();
            if (extra.Count > 0) opts = withImports.Invoke(opts, new object[] { DefaultImports.Concat(extra) });

            try
            {
                object task;
                if (state == null)
                {
                    var script = create.Invoke(null, new object[] { code, opts, null, assemblyLoader });
                    var run = script.GetType().GetMethods()
                        .First(m => m.Name == "RunAsync" && m.GetParameters().Length == 2 &&
                                    m.GetParameters()[1].ParameterType == typeof(CancellationToken));
                    task = run.Invoke(script, new object[] { null, CancellationToken.None });
                }
                else
                {
                    var cont = state.GetType().GetMethods()
                        .First(m => m.Name == "ContinueWithAsync" && !m.IsGenericMethod &&
                                    m.GetParameters().Length == 3 &&
                                    m.GetParameters()[2].ParameterType == typeof(CancellationToken));
                    task = cont.Invoke(state, new object[] { code, opts, CancellationToken.None });
                }
                var newState = task.GetType().GetProperty("Result").GetValue(task);
                state = newState;
                var ret = newState.GetType().GetProperty("ReturnValue").GetValue(newState);
                return new Outcome { ReturnValue = ret, HasReturnValue = HasValue(code) || ret != null };
            }
            catch (Exception e)
            {
                var inner = Unwrap(e);
                if (compilationErrorType.IsInstanceOfType(inner))
                {
                    var diags = (System.Collections.IEnumerable)compilationErrorType.GetProperty("Diagnostics").GetValue(inner);
                    var lines = diags.Cast<object>().Select(d => d.ToString()).ToList();
                    return new Outcome { CompileErrors = string.Join("\n", lines) };
                }
                return new Outcome { RuntimeError = inner };
            }
        }

        // A trailing expression without ';' is the script's value.
        static bool HasValue(string code) => !code.TrimEnd().EndsWith(";") && !code.TrimEnd().EndsWith("}");

        static Exception Unwrap(Exception e)
        {
            while (true)
            {
                if (e is TargetInvocationException tie && tie.InnerException != null) { e = tie.InnerException; continue; }
                if (e is AggregateException ae && ae.InnerExceptions.Count == 1) { e = ae.InnerExceptions[0]; continue; }
                return e;
            }
        }
    }
}
