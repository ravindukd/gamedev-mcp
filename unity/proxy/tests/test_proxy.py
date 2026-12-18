"""Tests for unity_mcp_proxy.py against a fake bridge (stdlib only).

    python3 -m unittest discover -s unity/proxy/tests
"""

from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PROXY = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "unity_mcp_proxy.py")
FAKE_TOOLS = [{"name": "get_app_info", "description": "fake", "inputSchema": {"type": "object", "properties": {}}},
              {"name": "slow", "description": "fake", "inputSchema": {"type": "object", "properties": {}}}]


class FakeBridge:
    """Minimal bridge: tools/list, and tools/call answering 'called <name> on <tag>'."""

    def __init__(self, tag: str, port: int = 0):
        outer = self
        self.tag = tag
        self.calls = 0

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *a):
                pass

            def do_POST(self):
                msg = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
                if msg["method"] == "tools/list":
                    res = {"tools": FAKE_TOOLS}
                else:
                    outer.calls += 1
                    name = msg["params"]["name"]
                    if name == "slow":
                        time.sleep(2)
                    res = {"content": [{"type": "text", "text": f"called {name} on {outer.tag}"}], "isError": False}
                body = json.dumps({"jsonrpc": "2.0", "id": msg["id"], "result": res}).encode()
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

        self.server = ThreadingHTTPServer(("127.0.0.1", port), Handler)
        self.port = self.server.server_address[1]
        self.url = f"http://127.0.0.1:{self.port}/mcp"
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    def close(self):
        self.server.shutdown()
        self.server.server_close()


class Proxy:
    def __init__(self, cwd: str, home: str, *args: str):
        env = dict(os.environ, HOME=home)
        for k in ("UNITY_MCP_PROJECT", "UNITY_MCP_URL"):
            env.pop(k, None)
        self.p = subprocess.Popen([sys.executable, PROXY, "--wait", "6", *args], cwd=cwd, env=env, text=True,
                                  stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
        self.next_id = 0
        self.responses: dict = {}
        self.lock = threading.Condition()
        threading.Thread(target=self._read, daemon=True).start()

    def _read(self):
        for line in self.p.stdout:
            msg = json.loads(line)
            with self.lock:
                self.responses[msg.get("id")] = (time.time(), msg)
                self.lock.notify_all()

    def send(self, method: str, params: dict | None = None) -> int:
        self.next_id += 1
        self.p.stdin.write(json.dumps({"jsonrpc": "2.0", "id": self.next_id, "method": method,
                                       "params": params or {}}) + "\n")
        self.p.stdin.flush()
        return self.next_id

    def wait(self, mid: int, timeout: float = 20) -> tuple[float, dict]:
        with self.lock:
            self.lock.wait_for(lambda: mid in self.responses, timeout)
            return self.responses[mid]

    def request(self, method: str, params: dict | None = None) -> dict:
        return self.wait(self.send(method, params))[1]

    def call(self, name: str) -> tuple[bool, str]:
        res = self.request("tools/call", {"name": name, "arguments": {}})["result"]
        return res["isError"], res["content"][0]["text"]

    def close(self):
        self.p.stdin.close()
        self.p.wait(timeout=10)


def make_project(root: str) -> str:
    os.makedirs(os.path.join(root, "ProjectSettings"))
    with open(os.path.join(root, "ProjectSettings", "ProjectVersion.txt"), "w") as f:
        f.write("m_EditorVersion: 6000.6.9f1\n")
    os.makedirs(os.path.join(root, "Assets", "Scripts"))
    return root


def write_server_file(project: str, url: str, pid: int) -> None:
    d = os.path.join(project, "Library", "UnityMcp")
    os.makedirs(d, exist_ok=True)
    with open(os.path.join(d, "server.json"), "w") as f:
        json.dump({"port": int(url.rsplit(":", 1)[1].split("/")[0]), "url": url, "pid": pid, "project": project}, f)


class ProxyTests(unittest.TestCase):
    def setUp(self):
        self.tmp = os.path.realpath(tempfile.mkdtemp())
        self.home = os.path.join(self.tmp, "home")
        os.makedirs(self.home)
        self.repo = os.path.join(self.tmp, "repo")
        self.project = make_project(os.path.join(self.repo, "unity", "Game"))
        self.bridges: list[FakeBridge] = []
        self.proxies: list[Proxy] = []

    def tearDown(self):
        for p in self.proxies:
            p.close()
        for b in self.bridges:
            b.close()
        shutil.rmtree(self.tmp, ignore_errors=True)

    def proxy(self, cwd: str | None = None, *args: str) -> Proxy:
        p = Proxy(cwd or self.repo, self.home, *args)
        self.proxies.append(p)
        return p

    def bridge(self, tag: str = "game", port: int = 0) -> FakeBridge:
        b = FakeBridge(tag, port)
        self.bridges.append(b)
        return b

    def test_initialize_and_ping_without_editor(self):
        p = self.proxy()
        t0 = time.time()
        res = p.request("initialize", {"protocolVersion": "2025-03-26"})
        self.assertEqual(res["result"]["protocolVersion"], "2025-03-26")
        self.assertEqual(p.request("ping"), {"jsonrpc": "2.0", "id": 2, "result": {}})
        self.assertLess(time.time() - t0, 2)

    def test_tools_list_without_editor_uses_snapshot(self):
        names = {t["name"] for t in self.proxy().request("tools/list")["result"]["tools"]}
        self.assertIn("execute_csharp", names)
        self.assertIn("get_job", names)

    def test_call_without_editor_is_a_clear_error(self):
        err, text = self.proxy().call("get_app_info")
        self.assertTrue(err)
        self.assertIn("No Unity editor is running for " + self.project, text)

    def test_forwards_to_the_project_editor_found_below_cwd(self):
        b = self.bridge()
        write_server_file(self.project, b.url, os.getpid())
        p = self.proxy()
        self.assertEqual(p.call("get_app_info"), (False, "called get_app_info on game"))
        p.request("tools/list")
        with open(os.path.join(self.home, ".cache", "unity-mcp", "tools.json")) as f:
            self.assertEqual([t["name"] for t in json.load(f)], ["get_app_info", "slow"])

    def test_finds_project_above_cwd(self):
        b = self.bridge()
        write_server_file(self.project, b.url, os.getpid())
        p = self.proxy(os.path.join(self.project, "Assets", "Scripts"))
        self.assertEqual(p.call("get_app_info"), (False, "called get_app_info on game"))

    def test_each_worktree_reaches_its_own_editor(self):
        other = make_project(os.path.join(self.tmp, "repo-wt", "unity", "Game"))
        a, b = self.bridge("main"), self.bridge("worktree")
        write_server_file(self.project, a.url, os.getpid())
        write_server_file(other, b.url, os.getpid())
        self.assertEqual(self.proxy(self.repo).call("x")[1], "called x on main")
        self.assertEqual(self.proxy(os.path.join(self.tmp, "repo-wt")).call("x")[1], "called x on worktree")

    def test_stale_server_file_means_no_editor(self):
        b = self.bridge()
        dead = subprocess.Popen([sys.executable, "-c", "pass"])
        dead.wait()
        write_server_file(self.project, b.url, dead.pid)
        err, text = self.proxy().call("get_app_info")
        self.assertTrue(err)
        self.assertIn("No Unity editor is running", text)

    def test_waits_through_a_domain_reload(self):
        probe = FakeBridge("probe")  # reserve a free port, then close it: the editor is "reloading"
        port = probe.port
        probe.close()
        write_server_file(self.project, f"http://127.0.0.1:{port}/mcp", os.getpid())
        p = self.proxy()
        mid = p.send("tools/call", {"name": "get_app_info", "arguments": {}})
        time.sleep(2)
        self.bridge("game", port)  # the editor is back
        _, res = p.wait(mid)
        self.assertFalse(res["result"]["isError"], res)
        self.assertEqual(res["result"]["content"][0]["text"], "called get_app_info on game")

    def test_gives_up_after_wait(self):
        probe = FakeBridge("probe")
        port = probe.port
        probe.close()
        write_server_file(self.project, f"http://127.0.0.1:{port}/mcp", os.getpid())
        t0 = time.time()
        err, text = self.proxy().call("get_app_info")
        self.assertTrue(err)
        self.assertIn("did not answer within 6 s", text)
        self.assertLess(time.time() - t0, 12)

    def test_calls_overlap(self):
        b = self.bridge()
        write_server_file(self.project, b.url, os.getpid())
        p = self.proxy()
        slow = p.send("tools/call", {"name": "slow", "arguments": {}})
        fast = p.send("tools/call", {"name": "get_app_info", "arguments": {}})
        t_slow, _ = p.wait(slow)
        t_fast, _ = p.wait(fast)
        self.assertLess(t_fast, t_slow)

    def test_explicit_url(self):
        b = self.bridge("pinned")
        p = self.proxy(self.tmp, "--url", b.url)
        self.assertEqual(p.call("y")[1], "called y on pinned")

    def test_bad_json_and_unknown_method(self):
        p = self.proxy()
        self.assertEqual(p.request("nope")["error"]["code"], -32601)
        p.p.stdin.write("{not json\n")
        p.p.stdin.flush()
        _, res = p.wait(None)
        self.assertEqual(res["error"]["code"], -32700)


if __name__ == "__main__":
    unittest.main()
