#!/usr/bin/env python3
"""End-to-end smoke test for the Unity MCP bridge (stdlib only).

    python3 unity/tests/smoke_test.py [--url http://127.0.0.1:9104/mcp] [--glb model.glb]

Runs every tool against a live editor or batch server. It works in the open scene and
under Assets/McpSmoke, and removes what it made (the scene is left unsaved). Use a scratch
project. --glb also imports a glTF model (needs glTFast; the test installs it if missing).
"""

from __future__ import annotations

import argparse
import base64
import json
import os
import sys
import tempfile
import threading
import time
import urllib.request

URL = "http://127.0.0.1:9104/mcp"
failures: list[str] = []
_id = 0


def call(name: str, args: dict | None = None, timeout: float = 600) -> tuple[bool, list[dict]]:
    global _id
    _id += 1
    body = json.dumps({"jsonrpc": "2.0", "id": _id, "method": "tools/call",
                       "params": {"name": name, "arguments": args or {}}}).encode()
    req = urllib.request.Request(URL, body, {"Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=timeout) as r:
        res = json.load(r)
    if "error" in res:
        return True, [{"type": "text", "text": json.dumps(res["error"])}]
    return res["result"]["isError"], res["result"]["content"]


def text(content: list[dict]) -> str:
    return "\n".join(c.get("text", "") for c in content if c["type"] == "text")


def check(label: str, cond: bool, detail: str = "") -> None:
    print(("PASS " if cond else "FAIL ") + label + ("" if cond else f"  -- {detail[:400]}"))
    if not cond:
        failures.append(label)


def ok(label: str, name: str, args: dict | None = None, expect: str | None = None) -> str:
    err, content = call(name, args)
    out = text(content)
    check(label, not err and (expect is None or expect in out), out)
    return out


def rpc(method: str, timeout: float = 30) -> float:
    """Send a bare JSON-RPC method and return the round trip in seconds."""
    body = json.dumps({"jsonrpc": "2.0", "id": 0, "method": method}).encode()
    req = urllib.request.Request(URL, body, {"Content-Type": "application/json"})
    t0 = time.time()
    with urllib.request.urlopen(req, timeout=timeout) as r:
        json.load(r)
    return time.time() - t0


def timed(name: str, args: dict | None = None) -> tuple[float, bool, list[dict]]:
    t0 = time.time()
    err, c = call(name, args)
    return time.time() - t0, err, c


EDIT_ASMDEF = json.dumps({
    "name": "McpSmoke.Tests.EditMode", "references": ["UnityEngine.TestRunner", "UnityEditor.TestRunner"],
    "includePlatforms": ["Editor"], "overrideReferences": True, "precompiledReferences": ["nunit.framework.dll"],
    "autoReferenced": False, "defineConstraints": ["UNITY_INCLUDE_TESTS"]})
EDIT_TESTS = """using NUnit.Framework;
namespace McpSmokeTests {
  public class EditSmoke {
    [Test] public void Passes() { Assert.AreEqual(2, 1 + 1); }
    [Test] public void Fails() { Assert.AreEqual(3, 1 + 1, "smoke failure message"); }
  }
}
"""
PLAY_ASMDEF = json.dumps({
    "name": "McpSmoke.Tests.PlayMode", "references": ["UnityEngine.TestRunner"],
    "overrideReferences": True, "precompiledReferences": ["nunit.framework.dll"],
    "autoReferenced": False, "defineConstraints": ["UNITY_INCLUDE_TESTS"]})
PLAY_TESTS = """using System.Collections;
using NUnit.Framework;
using UnityEngine.TestTools;
namespace McpSmokeTests {
  public class PlaySmoke {
    [UnityTest] public IEnumerator FrameAdvances() { int f = UnityEngine.Time.frameCount; yield return null; Assert.Greater(UnityEngine.Time.frameCount, f); }
  }
}
"""


def main_thread() -> dict:
    err, c = call("get_app_info")
    return json.loads(text(c)).get("main_thread", {}) if not err else {}


def busy_checks() -> None:
    """Status answers while the main thread is blocked; a queued call gets a busy error."""
    mt = main_thread()
    pickup = float(mt.get("pickup_timeout_s", 30))
    sleep_s = int(pickup + 8)
    blocker = threading.Thread(target=call, args=("execute_csharp", {
        "code": f"System.Threading.Thread.Sleep({sleep_s * 1000}); 1"}), daemon=True)
    blocker.start()
    time.sleep(2)
    t = rpc("ping")
    check("ping answers while main thread is blocked", t < 0.5, f"{t:.2f}s")
    dt, err, c = timed("get_app_info")
    info = json.loads(text(c)) if not err else {}
    busy = (info.get("main_thread") or {}).get("busy") or ""
    check("get_app_info answers while blocked", not err and dt < 0.5, f"{dt:.2f}s {text(c)[:200]}")
    check("get_app_info names the running tool", "execute_csharp" in busy, busy)
    t = rpc("tools/list")
    check("tools/list answers while blocked", t < 0.5, f"{t:.2f}s")
    dt, err, c = timed("execute_csharp", {"code": "2"})
    check("queued call returns 'Unity is busy'", err and "Unity is busy" in text(c) and dt < pickup + 4,
          f"{dt:.1f}s {text(c)[:200]}")
    blocker.join(timeout=sleep_s + 60)  # may return early as a job hand-off
    deadline = time.time() + sleep_s + 30
    while time.time() < deadline and not main_thread().get("responsive"):
        time.sleep(1)
    ok("main thread free again", "execute_csharp", {"code": "3"}, "result: 3")


def job_checks() -> None:
    """A call running past the reply window becomes a job; the same call joins it; get_job returns it."""
    reply = float(main_thread().get("reply_after_s", 45))
    run_s = int(reply + 6)
    ok("reset job counter", "execute_csharp", {"code": 'SessionState.SetInt("smokeJobRuns", 0); 0'})
    code = (f"System.Threading.Thread.Sleep({run_s * 1000}); "
            'SessionState.SetInt("smokeJobRuns", SessionState.GetInt("smokeJobRuns", 0) + 1); 42')
    results: dict = {}
    first = threading.Thread(target=lambda: results.update(first=timed("execute_csharp", {"code": code})), daemon=True)
    first.start()
    time.sleep(1)
    dt2, err2, c2 = timed("execute_csharp", {"code": code})  # identical call while the first runs
    first.join(timeout=run_s + 30)
    dt1, err1, c1 = results.get("first", (0, True, []))
    t1, t2 = text(c1), text(c2)
    import re
    m = re.search(r"as job (\d+)", t1)
    check("long call hands off a job id", not err1 and m is not None and dt1 < reply + 3, f"{dt1:.1f}s {t1[:200]}")
    check("identical call joins the job", not err2 and m is not None and f"Joined job {m.group(1)}" in t2, t2[:200])
    if m:
        jid = int(m.group(1))
        ok("get_job waits for the result", "get_job", {"id": jid, "wait_s": 30}, "result: 42")
        ok("get_job accepts a string id", "get_job", {"id": str(jid)}, "result: 42")
        ok("get_job lists jobs", "get_job", {}, f'"id": {jid}')
    ok("joined call ran once", "execute_csharp", {"code": 'SessionState.GetInt("smokeJobRuns", 0)'}, "result: 1")
    err, c = call("get_job", {"id": 999999})
    check("unknown job is isError", err and "No job" in text(c), text(c))


def alias_checks() -> None:
    ok("alias get_console_logs type/limit", "get_console_logs", {"type": "log", "limit": 5})
    ok("numeric strings and logType", "get_console_logs", {"count": "5", "logType": "Errors"})
    err, c = call("execute_csharp", {"code": "typeof(TestRunnerApi).Name"})
    check("unknown type names its namespace", err and "Hint: TestRunnerApi is" in text(c)
          and "UnityEditor.TestTools.TestRunner.Api" in text(c), text(c)[:400])
    ok("alias run_menu_item menu_path", "run_menu_item", {"menu_path": "Edit/Select All"})
    ok("play_mode action 'state' means status", "play_mode", {"action": "state"}, "edit mode")
    err, c = call("get_console_logs", {"bogus": 1})
    check("unknown argument shows an example", err and "Example: get_console_logs" in text(c), text(c))
    err, c = call("run_menu_item", {})
    check("missing argument shows an example", err and 'Example: run_menu_item {"path"' in text(c), text(c))


def test_runner_checks(project: str) -> None:
    names = {t.get("name") for t in tools_list()}
    if "run_tests" not in names:
        ok("add_package test-framework", "add_package", {"package": "com.unity.test-framework"})
        wait_for_server()
    base = os.path.join(project, "Assets", "McpSmoke", "Tests")
    for sub, asmdef, src in (("EditMode", EDIT_ASMDEF, EDIT_TESTS), ("PlayMode", PLAY_ASMDEF, PLAY_TESTS)):
        os.makedirs(os.path.join(base, sub), exist_ok=True)
        with open(os.path.join(base, sub, f"McpSmoke.Tests.{sub}.asmdef"), "w") as f:
            f.write(asmdef)
        with open(os.path.join(base, sub, f"{sub}Smoke.cs"), "w") as f:
            f.write(src)
    call("refresh_assets")
    wait_for_server()
    err, c = call("run_tests", {"mode": "EditMode", "filter": "McpSmokeTests"})
    check("run_tests refuses with unsaved scenes", err and "unsaved changes" in text(c), text(c))
    ok("open a saved scene for tests", "open_scene", {"path": "Assets/McpSmoke/TestScene.unity", "create": True,
                                                      "empty": True, "discard": True})
    err, c = call("run_tests", {"mode": "EditMode", "filter": "McpSmokeTests"})
    out = text(c)
    res = json.loads(out) if not err and out.startswith("{") else {}
    check("run_tests EditMode counts", res.get("passed") == 1 and res.get("failed") == 1, out[:400])
    check("run_tests reports the failure", "smoke failure message" in out, out[:400])
    err, c = call("run_tests", {"mode": "PlayMode", "filter": "McpSmokeTests"})
    deadline = time.time() + 180
    res = {}
    while time.time() < deadline:
        wait_for_server()
        e2, c2 = call("get_test_results")
        out = text(c2)
        res = json.loads(out) if not e2 and out.startswith("{") else {}
        if res.get("status") == "finished" and res.get("mode") == "PlayMode":
            break
        time.sleep(2)
    check("run_tests PlayMode survives the reload", res.get("passed") == 1 and res.get("failed") == 0,
          json.dumps(res)[:400])
    wait_for_server()
    for _ in range(60):  # back in edit mode before the next steps
        e3, c3 = call("play_mode", {"action": "status"})
        if "edit mode" in text(c3):
            break
        time.sleep(1)


def tools_list() -> list[dict]:
    body = json.dumps({"jsonrpc": "2.0", "id": 0, "method": "tools/list"}).encode()
    req = urllib.request.Request(URL, body, {"Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=30) as r:
        return json.load(r)["result"]["tools"]


def wait_for_server(seconds: float = 90) -> None:
    deadline = time.time() + seconds
    while time.time() < deadline:
        try:
            if not call("get_app_info", timeout=10)[0]:
                return
        except OSError:
            pass
        time.sleep(1.5)
    raise SystemExit("Unity MCP server did not come back after a domain reload.")


OBJ = """o McpSmokeMesh
v -0.5 0 -0.5
v 0.5 0 -0.5
v 0.5 0 0.5
v -0.5 0 0.5
v 0 1 0
f 1 2 5
f 2 3 5
f 3 4 5
f 4 1 5
f 4 3 2 1
"""


def main() -> int:
    global URL
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--url", default=URL)
    ap.add_argument("--glb", help="Also import this .glb (installs glTFast if needed).")
    ap.add_argument("--skip-busy", action="store_true", help="Skip the ~40 s blocked-main-thread checks.")
    ap.add_argument("--skip-tests", action="store_true", help="Skip run_tests (installs the Test Framework if missing).")
    opts = ap.parse_args()
    URL = opts.url

    info = json.loads(ok("get_app_info", "get_app_info"))
    print(f"Unity {info['unity_version']} at {info['project_path']} ({info['render_pipeline']})")
    check("get_app_info has main_thread", isinstance(info.get("main_thread"), dict), json.dumps(info)[:300])
    snapshot = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "proxy", "tools_snapshot.json")
    with open(snapshot) as f:
        snap = [t["name"] for t in json.load(f)]
    live = [t["name"] for t in tools_list()]
    check("proxy/tools_snapshot.json matches the live tool list (regenerate it if not)", snap == live,
          f"snapshot {snap} vs live {live}")
    if info["is_playing"]:
        ok("leave play mode", "play_mode", {"action": "exit"})
    if not opts.skip_busy:
        busy_checks()
        job_checks()
    alias_checks()

    # execute_csharp: state, results, logs, errors
    ok("execute_csharp builds objects", "execute_csharp", {"reset": True, "code": (
        'var root = new GameObject("McpSmoke");'
        'var cube = GameObject.CreatePrimitive(PrimitiveType.Cube); cube.name = "Box";'
        'cube.transform.SetParent(root.transform); cube.transform.localPosition = new Vector3(0, 0.5f, 0);'
        'Debug.Log("smoke log"); int smokeN = 20;\nsmokeN + 1')}, "result: 21")
    ok("execute_csharp keeps state", "execute_csharp", {"code": "smokeN * 2"}, "result: 40")
    ok("execute_csharp captures Debug.Log", "execute_csharp", {"code": 'Debug.Log("hello smoke"); 0'}, "hello smoke")
    err, c = call("execute_csharp", {"code": 'int x = "no";'})
    check("compile error is isError", err and "CS0029" in text(c), text(c))
    err, c = call("execute_csharp", {"code": 'throw new System.Exception("smoke boom");'})
    check("exception is isError", err and "smoke boom" in text(c), text(c))
    err, c = call("execute_csharp", {"bogus": 1, "code": "1"})
    check("unknown argument is isError", err and "bogus" in text(c), text(c))
    err, c = call("get_object_info", {})
    check("missing argument is isError", err and "target" in text(c), text(c))

    # inspection
    scene = json.loads(ok("get_scene_info", "get_scene_info", {"root": "McpSmoke"}))
    check("scene lists child", scene["hierarchy"][0]["children"][0]["name"] == "Box", json.dumps(scene)[:300])
    obj = json.loads(ok("get_object_info", "get_object_info", {"target": "McpSmoke/Box", "component": "MeshFilter"}))
    check("object transform", obj["transform"]["local_position"] == [0, 0.5, 0], json.dumps(obj["transform"]))
    ok("set_properties", "set_properties", {"target": "McpSmoke/Box", "component": "Transform",
                                            "properties": {"m_LocalScale": [2, 1, 2]}}, "[2, 1, 2]")
    ok("set_properties add_if_missing", "set_properties", {"target": "McpSmoke/Box", "component": "Rigidbody",
                                                           "properties": {"m_Mass": 3}, "add_if_missing": True})
    err, c = call("set_properties", {"target": "McpSmoke/Box", "component": "Transform", "properties": {"m_Nope": 1}})
    check("bad property is isError", err and "m_LocalPosition" in text(c), text(c))
    logs = json.loads(ok("get_console_logs", "get_console_logs", {"count": 20}))
    check("console has smoke log", any("hello smoke" in e["message"] for e in logs["entries"]), json.dumps(logs)[:300])

    # assets: OBJ (built-in importer), prefab, instance
    tmp = tempfile.mkdtemp()
    obj_path = os.path.join(tmp, "smoke_pyramid.obj")
    with open(obj_path, "w") as f:
        f.write(OBJ)
    ok("import_asset .obj", "import_asset", {"source": obj_path, "destination": "Assets/McpSmoke/Models",
                                             "overwrite": True}, "\"triangles\": 6")
    ok("create_prefab from model", "create_prefab", {"source": "Assets/McpSmoke/Models/smoke_pyramid.obj",
                                                     "path": "Assets/McpSmoke/Pyramid.prefab", "overwrite": True,
                                                     "add_mesh_colliders": True}, "\"colliders\": 1")
    ok("create_prefab from scene", "create_prefab", {"source": "McpSmoke", "path": "Assets/McpSmoke/Root.prefab",
                                                     "overwrite": True, "connect": False})
    ok("instantiate", "instantiate", {"asset": "Assets/McpSmoke/Pyramid.prefab", "parent": "McpSmoke",
                                      "position": [3, 0, 0], "name": "Pyramid"}, "McpSmoke/Pyramid")

    if opts.glb:
        err, c = call("import_asset", {"source": opts.glb, "destination": "Assets/McpSmoke/Models", "overwrite": True})
        if err and "gltfast" in text(c).lower():
            ok("add_package glTFast", "add_package", {"package": "com.unity.cloud.gltfast"})
            wait_for_server()
            err, c = call("import_asset", {"source": opts.glb, "destination": "Assets/McpSmoke/Models", "overwrite": True})
        check("import_asset .glb", not err and "GltfImporter" in text(c), text(c))

    # previews
    for label, args in [("render_preview target", {"target": "McpSmoke", "views": ["iso", "top"], "max_size": 256}),
                        ("render_preview asset", {"target": "Assets/McpSmoke/Pyramid.prefab", "max_size": 256}),
                        ("capture_game", {"max_size": 256})]:
        name = "capture_game" if label == "capture_game" else "render_preview"
        err, c = call(name, args)
        if name == "capture_game" and err and "no camera" in text(c):
            print("SKIP capture_game (scene has no MainCamera)")
            continue
        images = [base64.b64decode(x["data"]) for x in c if x["type"] == "image"]
        check(label, not err and images and all(i[:8] == b"\x89PNG\r\n\x1a\n" for i in images), text(c))

    ok("run_menu_item", "run_menu_item", {"path": "Edit/Select All"})
    err, c = call("run_menu_item", {"path": "No/Such/Item"})
    check("bad menu item is isError", err, text(c))

    # refresh_assets: a broken script reports errors, fixing it reloads the domain
    project = info["project_path"]
    script = os.path.join(project, "Assets", "McpSmoke", "SmokeScript.cs")
    with open(script, "w") as f:
        f.write('public static class SmokeScript { public static int V() { return "x"; } }\n')
    err, c = call("refresh_assets")
    check("refresh_assets reports compile errors", err and "SmokeScript.cs" in text(c), text(c))
    with open(script, "w") as f:
        f.write("public static class SmokeScript { public static int V() { return 7; } }\n")
    err, c = call("refresh_assets")
    check("refresh_assets compiles", not err, text(c))
    wait_for_server()
    ok("new script is callable", "execute_csharp", {"code": "SmokeScript.V()"}, "result: 7")

    if not opts.skip_tests:
        test_runner_checks(project)

    # cleanup
    ok("cleanup", "execute_csharp", {"code": (
        'foreach (var n in new[] { "McpSmoke" }) { var g = GameObject.Find(n); if (g) UnityEngine.Object.DestroyImmediate(g); }'
        'AssetDatabase.DeleteAsset("Assets/McpSmoke"); "cleaned"')}, "cleaned")
    err, c = call("refresh_assets")
    wait_for_server()

    print(f"\n{len(failures)} failure(s): {', '.join(failures)}" if failures else "\nAll smoke checks passed.")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
