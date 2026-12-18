#!/usr/bin/env python3
"""stdio MCP proxy for the Unity bridge (stdlib only).

    MCP client config: {"mcpServers": {"unity": {"command": "python3",
                                                  "args": ["/path/to/unity/proxy/unity_mcp_proxy.py"]}}}

Registered instead of the bridge's HTTP URL, it makes the 'unity' server always connect
and lets each session reach its own editor:

- Finds the Unity project for the session from the working directory (the project
  itself, a parent, or a child up to two levels down, e.g. <repo>/unity/MyGame), or
  UNITY_MCP_PROJECT. The editor for that project is found through
  <project>/Library/UnityMcp/server.json, which the bridge writes (port 9104-9119).
- Answers initialize and ping itself, and serves tools/list from the live editor, or
  from the last list it saw (cache), or from the snapshot shipped next to this file,
  so the client never marks the server as failed because Unity was closed or reloading.
- Forwards every tools/call. While the editor reloads scripts (server.json present,
  editor process alive, port refusing) it waits up to 30 s instead of failing. With no
  editor running it returns a clear tool error.

Options: --project PATH, --url URL (skip discovery), --wait SECONDS (default 30).
Logs go to stderr.
"""

from __future__ import annotations

import argparse
import json
import os
import socket
import sys
import threading
import time
import urllib.error
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
SNAPSHOT = os.path.join(HERE, "tools_snapshot.json")
CACHE = os.path.join(os.path.expanduser("~"), ".cache", "unity-mcp", "tools.json")
LEGACY_URL = "http://127.0.0.1:9104/mcp"
SUPPORTED = ("2025-06-18", "2025-03-26", "2024-11-05")
INSTRUCTIONS = (
    "Unity MCP: build and inspect scenes, prefabs and assets in a live Unity Editor. Work in a loop: "
    "execute_csharp (UnityEngine + UnityEditor, return a value) or the asset tools to build, get_scene_info / "
    "get_object_info / get_console_logs to check, render_preview to look. Unity is Y-up, left-handed, metres. "
    "After writing .cs files call refresh_assets, which waits for the compile; the proxy waits through the "
    "domain reload. A call running past 45 s replies with a job id: get it with get_job. Use AssetDatabase "
    "paths (Assets/...) and save scenes with save_scene."
)


def log(msg: str) -> None:
    print(f"[unity-mcp-proxy] {msg}", file=sys.stderr, flush=True)


# ---------- finding the project and its editor ----------

def is_project(path: str) -> bool:
    return os.path.isfile(os.path.join(path, "ProjectSettings", "ProjectVersion.txt"))


def find_projects(start: str) -> list[str]:
    """Unity projects at, above or up to two levels below start; nearest first."""
    start = os.path.realpath(start)
    found: list[str] = []
    p = start
    for _ in range(6):
        if is_project(p):
            found.append(p)
        parent = os.path.dirname(p)
        if parent == p:
            break
        p = parent
    if found:
        return found[:1]
    skip = {".git", "node_modules", "Library", "Temp", "Logs", ".venv", "venv"}
    for depth1 in sorted(os.listdir(start)) if os.path.isdir(start) else []:
        a = os.path.join(start, depth1)
        if depth1 in skip or depth1.startswith(".") or not os.path.isdir(a):
            continue
        if is_project(a):
            found.append(a)
            continue
        try:
            names = sorted(os.listdir(a))
        except OSError:
            continue
        for depth2 in names:
            b = os.path.join(a, depth2)
            if depth2 not in skip and not depth2.startswith(".") and os.path.isdir(b) and is_project(b):
                found.append(b)
    return found


def pid_alive(pid: int) -> bool:
    try:
        os.kill(pid, 0)
        return True
    except ProcessLookupError:
        return False
    except PermissionError:
        return True


def read_server_file(project: str) -> dict | None:
    try:
        with open(os.path.join(project, "Library", "UnityMcp", "server.json")) as f:
            info = json.load(f)
        if not isinstance(info, dict) or "url" not in info:
            return None
        if isinstance(info.get("pid"), int) and not pid_alive(info["pid"]):
            return None  # stale file from an editor that crashed
        return info
    except (OSError, ValueError):
        return None


def port_open(url: str) -> bool:
    try:
        host_port = url.split("//", 1)[1].split("/", 1)[0]
        host, port = host_port.rsplit(":", 1)
        with socket.create_connection((host, int(port)), timeout=0.5):
            return True
    except (OSError, ValueError, IndexError):
        return False


class Target:
    """Where calls go: a fixed URL, or the editor of the session's project."""

    def __init__(self, url: str | None, project: str | None, cwd: str):
        self.fixed_url = url
        self.projects = [os.path.realpath(project)] if project else ([] if url else find_projects(cwd))
        self.cwd = cwd

    def describe(self) -> str:
        if self.fixed_url:
            return self.fixed_url
        if self.projects:
            return ", ".join(self.projects)
        return f"no Unity project under {self.cwd}"

    def resolve(self) -> tuple[str | None, str]:
        """(url, state). state: 'ready', 'reloading', 'no-editor' or 'no-project'."""
        if self.fixed_url:
            return self.fixed_url, "ready" if port_open(self.fixed_url) else "reloading"
        if not self.projects:
            # Not inside a project: talk to the default port, as the plain HTTP registration did.
            return LEGACY_URL, "ready" if port_open(LEGACY_URL) else "no-project"
        for p in self.projects:
            info = read_server_file(p)
            if info:
                return info["url"], "ready" if port_open(info["url"]) else "reloading"
        # An editor running an older bridge writes no server.json: accept 9104 only if it serves this project.
        if port_open(LEGACY_URL) and self._legacy_serves(self.projects):
            return LEGACY_URL, "ready"
        return None, "no-editor"

    @staticmethod
    def _legacy_serves(projects: list[str]) -> bool:
        try:
            res = post(LEGACY_URL, {"jsonrpc": "2.0", "id": 0, "method": "tools/call",
                                    "params": {"name": "get_app_info", "arguments": {}}}, timeout=5)
            text = res["result"]["content"][0]["text"]
            path = json.loads(text).get("project_path", "")
            return os.path.realpath(path) in projects
        except (OSError, ValueError, KeyError, IndexError, TypeError):
            return False


# ---------- HTTP to the bridge ----------

def post(url: str, msg: dict, timeout: float = 600) -> dict:
    req = urllib.request.Request(url, json.dumps(msg).encode(), {"Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=timeout) as r:
        return json.load(r)


def forward(target: Target, msg: dict, wait_s: float) -> dict:
    """Send msg to the editor, waiting through domain reloads. Returns a JSON-RPC response."""
    deadline = time.time() + wait_s
    last = ""
    while True:
        url, state = target.resolve()
        if state == "ready":
            try:
                return post(url, msg)
            except urllib.error.HTTPError as e:
                try:
                    return json.load(e)
                except ValueError:
                    last = f"HTTP {e.code}"
            except (urllib.error.URLError, ConnectionError, socket.timeout, OSError) as e:
                last = str(getattr(e, "reason", e))  # reload started between check and send
        elif state in ("no-editor", "no-project"):
            return tool_error(msg, no_editor_text(target))
        if time.time() >= deadline:
            return tool_error(msg, f"The Unity editor for {target.describe()} did not answer within {wait_s:.0f} s "
                                   f"(still reloading or busy; last error: {last or state}). Retry, or check the editor.")
        time.sleep(0.5)


def no_editor_text(target: Target) -> str:
    if not target.projects and not target.fixed_url:
        return (f"No Unity project was found under {target.cwd} and no editor answers on 9104. Run the session "
                "inside a Unity project folder or set UNITY_MCP_PROJECT.")
    return (f"No Unity editor is running for {target.describe()}. Open the project in the Unity Editor (the MCP "
            "bridge starts with it) or run unity/scripts/serve_batch.sh <project> for a headless one.")


def tool_error(msg: dict, text: str) -> dict:
    if msg.get("method") == "tools/call":
        return {"jsonrpc": "2.0", "id": msg.get("id"),
                "result": {"content": [{"type": "text", "text": text}], "isError": True}}
    return {"jsonrpc": "2.0", "id": msg.get("id"), "error": {"code": -32000, "message": text}}


# ---------- tool list ----------

def load_tools(path: str) -> list | None:
    try:
        with open(path) as f:
            tools = json.load(f)
        return tools if isinstance(tools, list) and tools else None
    except (OSError, ValueError):
        return None


def save_cache(tools: list) -> None:
    try:
        os.makedirs(os.path.dirname(CACHE), exist_ok=True)
        tmp = CACHE + ".tmp"
        with open(tmp, "w") as f:
            json.dump(tools, f)
        os.replace(tmp, CACHE)
    except OSError as e:
        log(f"could not write {CACHE}: {e}")


def tools_list(target: Target, msg: dict) -> dict:
    url, state = target.resolve()
    if state == "ready":
        try:
            res = post(url, msg, timeout=10)
            tools = res.get("result", {}).get("tools")
            if tools:
                save_cache(tools)
                return res
        except (OSError, ValueError) as e:
            log(f"tools/list from {url} failed: {e}")
    tools = load_tools(CACHE) or load_tools(SNAPSHOT) or []
    return {"jsonrpc": "2.0", "id": msg.get("id"), "result": {"tools": tools}}


# ---------- stdio loop ----------

def handle(target: Target, msg: dict, wait_s: float) -> dict | None:
    if "id" not in msg:
        return None  # notification or client response
    method = msg.get("method", "")
    mid = msg.get("id")
    if method == "initialize":
        requested = (msg.get("params") or {}).get("protocolVersion")
        return {"jsonrpc": "2.0", "id": mid, "result": {
            "protocolVersion": requested if requested in SUPPORTED else SUPPORTED[0],
            "capabilities": {"tools": {"listChanged": False}},
            "serverInfo": {"name": "unity-mcp-proxy", "version": "1.0.0"},
            "instructions": INSTRUCTIONS,
        }}
    if method == "ping":
        return {"jsonrpc": "2.0", "id": mid, "result": {}}
    if method == "tools/list":
        return tools_list(target, msg)
    if method == "tools/call":
        return forward(target, msg, wait_s)
    return {"jsonrpc": "2.0", "id": mid, "error": {"code": -32601, "message": f"Method not found: {method}"}}


def main() -> int:
    ap = argparse.ArgumentParser(description="stdio MCP proxy for the Unity bridge")
    ap.add_argument("--project", default=os.environ.get("UNITY_MCP_PROJECT"))
    ap.add_argument("--url", default=os.environ.get("UNITY_MCP_URL"))
    ap.add_argument("--wait", type=float, default=float(os.environ.get("UNITY_MCP_PROXY_WAIT", 30)))
    opts = ap.parse_args()
    target = Target(opts.url, opts.project, os.getcwd())
    log(f"target: {target.describe()}")
    out_lock = threading.Lock()

    def reply(out: dict | None) -> None:
        if out is None:
            return
        with out_lock:
            sys.stdout.write(json.dumps(out) + "\n")
            sys.stdout.flush()

    def run(msg: dict) -> None:
        try:
            reply(handle(target, msg, opts.wait))
        except Exception as e:  # noqa: BLE001 - never let the proxy die on one request
            reply(tool_error(msg, f"Proxy error: {e}"))

    workers = []
    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue
        try:
            msg = json.loads(line)
        except ValueError:
            reply({"jsonrpc": "2.0", "id": None, "error": {"code": -32700, "message": "Parse error: invalid JSON."}})
            continue
        if isinstance(msg, list):
            reply({"jsonrpc": "2.0", "id": None, "error": {"code": -32600, "message": "Batch requests are not supported."}})
        elif not isinstance(msg, dict):
            reply({"jsonrpc": "2.0", "id": None, "error": {"code": -32600, "message": "Invalid request."}})
        elif msg.get("method") in ("initialize", "ping") or "id" not in msg:
            run(msg)  # instant; keeps initialize ordered before anything else
        else:
            t = threading.Thread(target=run, args=(msg,), daemon=True)  # calls can overlap (get_job, get_app_info)
            t.start()
            workers.append(t)
            workers = [w for w in workers if w.is_alive()]
    for t in workers:  # stdin closed: finish what is in flight
        t.join(timeout=600)
    return 0


if __name__ == "__main__":
    sys.exit(main())
