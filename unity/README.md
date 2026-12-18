# Unity MCP

An embedded MCP server for the Unity 6 Editor (6000.0 and later). It's an Editor-only package written in plain C# with no dependencies. It runs inside the interactive editor or a headless `-batchmode` editor and serves Streamable HTTP at `http://127.0.0.1:9104/mcp` (a second editor takes the next free port up to 9119 and says which in `Library/UnityMcp/server.json`). Agents reach it through a small stdio proxy that finds the right editor for each session. It follows [the bridge spec](../docs/bridge-spec.md): stateless JSON responses, a local-only Origin check, and every tool call runs on Unity's main thread.

## Tools

| Tool | What it does |
|---|---|
| `get_app_info` | Unity version, project, build target, play/compile state, last compile errors, render pipeline, active scene, batch mode, port, and `main_thread` (responsive, busy reason, running tool). Answers even while Unity is busy. |
| `execute_csharp` | Runs C# with Roslyn scripting. `UnityEngine`, `UnityEditor` and the project's assemblies are referenced. REPL style: variables persist until `reset` or a domain reload, and a trailing expression without `;` is the result. `Debug.Log` and `Console` output are captured. Compile errors and exceptions return `isError`. |
| `get_scene_info` | Loaded scenes (or the open prefab stage) as a hierarchy: components, triangle counts, prefab links, totals. |
| `get_object_info` | One GameObject or asset. Transform, world bounds and every component's serialized properties as the Inspector shows them. For assets: sub-assets, importer settings, and mesh, texture or material details. |
| `get_console_logs` | Recent Console entries, including compile errors and logs from before a domain reload. |
| `set_properties` | Sets serialized properties on a component, asset or importer with Undo. Takes vectors, colours, euler rotations, lenient enum names (`"Soft"` matches "Soft Shadows") and references by path. `add_if_missing` adds the component. |
| `import_asset` | Copies a file into `Assets/` and imports it: fbx, obj, glb/gltf (with glTFast), textures, audio. `.gltf` brings its `.bin` and images. Optional importer settings. Returns sub-assets, triangles and bounds. |
| `create_prefab` | Saves a prefab from a scene object (connected by default) or from a model asset (a prefab variant), optionally adding mesh colliders. |
| `instantiate` | Places a prefab or model in the scene as a linked instance, with Undo. |
| `open_scene` / `save_scene` | Opens, creates or saves scenes. Refuses to drop unsaved changes unless told to. |
| `refresh_assets` | Picks up files written to disk and waits for imports and compiles. Returns compile errors, or returns early when Unity reloads its domain. |
| `run_menu_item` | Runs any editor menu command. |
| `add_package` | Installs a package (id, id@version, git URL or `file:`) and waits for it to resolve and compile. |
| `render_preview` | PNG previews auto-framed from `iso`, `iso_back`, `front`, `back`, `left`, `right`, `top`, `bottom`. It can frame a scene object, a whole scene or an isolated prefab/model asset, or render through a scene camera or the Scene view's angle. Works with Built-in, URP and HDRP. |
| `play_mode` | Enters, exits, pauses, resumes or steps Play mode, or reports its state. |
| `capture_game` | The Game view image (including overlay UI) while playing; the main camera otherwise. |
| `run_tests` | Runs EditMode or PlayMode tests through the Test Framework's `TestRunnerApi` (regex `filter`, exact `tests`, `categories`, `assemblies`) and returns pass/fail/skip counts and each failure with its message and stack. Refuses while scenes have unsaved changes unless `save_scenes`. Only present when `com.unity.test-framework` is installed. |
| `get_test_results` | The last run's result, including a PlayMode run that went through a domain reload (`status`: running, started, finished). |
| `get_job` | The result of a long call. Any call still running after 45 s replies with a job id instead of timing out; `get_job {id, wait_s}` waits up to 50 s and returns the kept result (also across a domain reload). Without `id` it lists recent jobs. Answers while Unity is busy. |
| `quit_editor` | Exits a batch server (an interactive editor needs `force`). |

Unity is Y-up, left-handed, metres, and models face +Z. glTF from Blender (Y-up, right-handed) is converted by glTFast on import.

## Install

```bash
unity/install.sh /path/to/UnityProject       # add the package and print the MCP config
unity/install.sh /path/to/UnityProject --uninstall
unity/install.sh --register-only             # only print the MCP config
```

The installer adds `"com.gamedev.unity-mcp": "file:<this checkout>/unity/com.gamedev.unity-mcp"` to the project's `Packages/manifest.json` and prints the config to add to your MCP client: a stdio server that runs `python3 <this checkout>/unity/proxy/unity_mcp_proxy.py` (`--http` prints the plain URL instead). Open the project and the server starts on its own. **Tools > MCP** starts or stops it and turns autostart off. `UNITY_MCP_AUTOSTART=0` disables it, `UNITY_MCP_PORT` changes the port and `UNITY_MCP_PICKUP_TIMEOUT` (seconds, default 30) sets how long a call waits for a busy main thread. With two editors open (another project, or a git worktree of the same one), the second takes 9105, and so on up to 9119; each writes its port to `Library/UnityMcp/server.json`. `UNITY_MCP_PORT` pins a port and turns the fallback off.

### Proxy

`unity/proxy/unity_mcp_proxy.py` (stdlib only) is what your MCP client starts for the `unity` server:

- It finds the Unity project from the session's working directory (the folder itself, a parent, or up to two levels down, like `<repo>/unity/MyGame`) or `UNITY_MCP_PROJECT`, then that project's editor through `server.json`. A session in a worktree reaches the worktree's editor.
- `initialize` and `ping` are answered by the proxy, and `tools/list` comes from the editor or, when Unity is closed, from `~/.cache/unity-mcp/tools.json` or the shipped `tools_snapshot.json`. The server always connects.
- Calls wait up to 30 s (`--wait`) while the editor reloads scripts. With no editor running they return "No Unity editor is running for <project>".
- `--url` skips discovery. Calls run in parallel, so `get_job` and `get_app_info` aren't held up behind a long call.

Run the installer from the checkout you keep, because the package path points at it. Edits to the package reach the project on the next refresh, and an agent can trigger that refresh with `refresh_assets`.

### Headless

```bash
unity/scripts/serve_batch.sh /path/to/UnityProject [--port 9104] [--nographics]
```

This runs `Unity -batchmode -executeMethod UnityMcp.Batch.Serve` with the project's own editor version from Unity Hub. It keeps serving across script compiles and stops on `quit_editor`, Ctrl+C or SIGTERM. Leave out `--nographics` if you need `render_preview`. Unity locks a project to one editor at a time, so close the project in the UI first.

## Test

```bash
python3 tests/conformance.py --strict http://127.0.0.1:9104/mcp
python3 unity/tests/smoke_test.py [--glb model.glb]   # every tool, end to end (--skip-busy, --skip-tests)
python3 -m unittest discover -s unity/proxy/tests      # proxy against a fake bridge
python3 unity/tests/ports_test.py <project A> <project B>  # two headless editors, two ports
```

The smoke test works in the open scene and in `Assets/McpSmoke`, then removes what it made. Run it on a scratch project. It blocks the main thread to check the busy path and the job hand-off (about 50 s plus 75 s with the default windows; start the server with `UNITY_MCP_REPLY_AFTER=8 UNITY_MCP_PICKUP_TIMEOUT=5` to make it quick), checks that `proxy/tools_snapshot.json` matches the live tool list (regenerate it when tools change), and installs `com.unity.test-framework` if missing to check `run_tests`. `--glb` also imports a glTF model, installing glTFast if it's missing.

## Implementation notes

- **Main thread.** The HTTP server is a small HTTP/1.1 listener on background threads. Tool calls are queued and run from `EditorApplication.update`, which keeps ticking while Unity is in the background. Tools that wait (compiles, package installs, Play mode) return a `Pending` that's polled each update, so the main thread never blocks.
- **Busy editor.** `initialize`, `ping`, `tools/list` and `get_app_info` are answered on the HTTP thread, `get_app_info` from a snapshot the main thread refreshes every 0.5 s plus live `main_thread` health. Any other call that the main thread doesn't pick up within 30 s gets an `isError` result, "Unity is busy: running execute_csharp for 41 s" (or compiling, importing, blocked), and is never run later. Before this, status checks queued behind a long call and the client timed out.
- **Long calls.** The client times out around 60 s, but builds, Build Cells or shader compiles take longer. A call still running after 45 s (`UNITY_MCP_REPLY_AFTER`) is answered with a job id while Unity keeps working; the result waits for `get_job`. A call identical to one still queued or running (same tool and arguments) joins it, so a retry after a timeout never starts a second build. The last 30 results are kept in `SessionState` through domain reloads.
- **Ports.** Before binding, the server checks that nothing answers on the port: with `ReuseAddress` (needed to rebind after a domain reload) Mono on macOS let a second editor bind 9104 as well, and both shared it. An editor keeps its port across reloads.
- **Lenient arguments.** Common wrong guesses are mapped to real names (`get_console_logs` `type`/`limit`, `run_menu_item` `menu_path`, `play_mode` `start`/`stop`/`state`), taken from agent transcripts. Argument errors end with a valid example call. Numbers and booleans sent as strings are accepted, and `execute_csharp` compile errors about an unknown name list the namespaces that have it.
- **Optional tools.** `run_tests` lives in `Editor/TestRunner`, an assembly that only compiles with the Test Framework (`versionDefines`). Its `[McpToolRegistrar]` method is found through `TypeCache`, so the core package keeps no dependencies.
- **Domain reloads.** Compiling scripts or entering Play mode unloads all C# state. Before the reload the listener closes and every waiting request gets an answer: "reloading, retry", or a normal result for `refresh_assets`/`play_mode`. `[InitializeOnLoad]` starts the server again afterwards. Clients see the port refuse connections for a few seconds.
- **Startup.** The server starts from the static constructor, not `EditorApplication.delayCall`. delayCall was seen not to fire on a cold start and in an idle editor.
- **C# scripting.** Unity's Mono ships Roslyn 3.7 with the scripting API in `MonoBleedingEdge/lib/mono/4.5`. The bridge loads it by reflection, so the package carries no DLLs. Two workarounds:
  - **Assembly loader.** Mono has a stub `AssemblyLoadContext`, so Roslyn picks its .NET Core loader, whose `LoadFromStream` throws. The bridge swaps in Roslyn's desktop loader, which uses `Assembly.Load(byte[])`.
  - **File handles.** References are built with `MetadataReference.CreateFromFile`, which reads and closes each file, and cached per domain. `ScriptOptions.WithReferences(Assembly[])` kept a file handle per assembly on every call, and those survived domain reloads until Unity's own compiler failed.

  Each snippet loads a small in-memory assembly until the next domain reload. Unity's planned CoreCLR runtime will need this revisited; the Unity 6.6 analyzer warnings UAC0005, UAC0007 and UAC0020 are suppressed in `CSharpRunner.cs` for that reason.
- **Previews.** Under URP/HDRP, `render_preview` uses `RenderPipeline.SubmitRenderRequest`; under Built-in it uses `Camera.Render`. Asset previews instantiate the asset far below the scene on layer 31 and cull everything else. `capture_game` reads the Game view's own render texture (`PlayModeView.m_TargetTexture`) and flips it upright on Metal/D3D/Vulkan, because `ScreenCapture` only works at end of frame inside the player loop.
- **Console.** `get_console_logs` reads Unity's internal `LogEntries` store by reflection, so it sees exactly what the Console window shows.
