#!/usr/bin/env python3
"""Two headless editors on two projects take different ports and say so in server.json.

    python3 unity/tests/ports_test.py <project A> <project B>

Both projects need the com.gamedev.unity-mcp package and must not be open in an editor.
Starts both with unity/scripts/serve_batch.sh (no --port), checks each
Library/UnityMcp/server.json (distinct ports in 9104-9119, live pid, right project,
answers ping), then quits both and checks the files are removed.
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
import time
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
SERVE = os.path.join(HERE, "..", "scripts", "serve_batch.sh")
failures: list[str] = []


def check(label: str, cond: bool, detail: str = "") -> None:
    print(("PASS " if cond else "FAIL ") + label + ("" if cond else f"  -- {detail[:300]}"))
    if not cond:
        failures.append(label)


def rpc(url: str, method: str, params: dict | None = None, timeout: float = 30) -> dict:
    body = json.dumps({"jsonrpc": "2.0", "id": 1, "method": method, "params": params or {}}).encode()
    req = urllib.request.Request(url, body, {"Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=timeout) as r:
        return json.load(r)


def server_file(project: str) -> str:
    return os.path.join(project, "Library", "UnityMcp", "server.json")


def wait_for(project: str, seconds: float = 240) -> dict | None:
    deadline = time.time() + seconds
    while time.time() < deadline:
        try:
            with open(server_file(project)) as f:
                info = json.load(f)
            rpc(info["url"], "ping", timeout=5)
            return info
        except (OSError, ValueError, KeyError):
            time.sleep(2)
    return None


def main() -> int:
    if len(sys.argv) != 3:
        print(__doc__)
        return 2
    projects = [os.path.realpath(p) for p in sys.argv[1:]]
    env = {k: v for k, v in os.environ.items() if k != "UNITY_MCP_PORT"}
    procs = []
    infos = []
    try:
        for p in projects:  # one after the other, so the port order is predictable
            if os.path.exists(server_file(p)):
                os.remove(server_file(p))  # stale file from a crashed editor
            procs.append(subprocess.Popen(["bash", SERVE, p, "--nographics"], env=env,
                                          stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL))
            infos.append(wait_for(p))
        for p, info in zip(projects, infos):
            name = os.path.basename(p)
            check(f"{name} wrote server.json", info is not None)
            if not info:
                continue
            check(f"{name} port in 9104-9119", 9104 <= info["port"] <= 9119, str(info))
            check(f"{name} server.json names its project", os.path.realpath(info["project"]) == p, str(info))
            res = rpc(info["url"], "tools/call", {"name": "get_app_info", "arguments": {}})
            app = json.loads(res["result"]["content"][0]["text"])
            check(f"{name} answers for its own project", os.path.realpath(app["project_path"]) == p, app["project_path"])
        ports = [i["port"] for i in infos if i]
        check("the two editors use different ports", len(set(ports)) == 2, str(ports))
    finally:
        for info in infos:
            if info:
                try:
                    rpc(info["url"], "tools/call", {"name": "quit_editor", "arguments": {}}, timeout=10)
                except OSError:
                    pass
        for proc in procs:
            try:
                proc.wait(timeout=60)
            except subprocess.TimeoutExpired:
                proc.terminate()
    for p in projects:
        check(f"{os.path.basename(p)} removed server.json on quit", not os.path.exists(server_file(p)))
    print(f"\n{len(failures)} failure(s)" if failures else "\nAll port checks passed.")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
