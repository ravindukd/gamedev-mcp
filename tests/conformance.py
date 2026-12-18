#!/usr/bin/env python3
"""MCP bridge conformance checks (stdlib only). See docs/bridge-spec.md.

    python3 tests/conformance.py http://127.0.0.1:9101/mcp
    python3 tests/conformance.py --stdio "python3 audio/audio_mcp.py"

Exits non-zero if any check fails.
"""

from __future__ import annotations

import argparse
import json
import shlex
import subprocess
import sys
import urllib.error
import urllib.request
from typing import Any, Optional


class HttpTransport:
    def __init__(self, url: str, timeout: float = 30.0):
        self.url, self.timeout = url, timeout

    def raw(self, body: bytes, headers: Optional[dict] = None, method: str = "POST"):
        req = urllib.request.Request(self.url, data=body if method == "POST" else None, method=method,
                                     headers={"Content-Type": "application/json", **(headers or {})})
        try:
            with urllib.request.urlopen(req, timeout=self.timeout) as r:
                return r.status, r.read()
        except urllib.error.HTTPError as e:
            return e.code, e.read()

    def send(self, msg: dict) -> Optional[dict]:
        status, data = self.raw(json.dumps(msg).encode())
        if "id" not in msg:
            if status not in (200, 202):
                raise AssertionError(f"notification: HTTP {status}")
            return None
        if status != 200:
            raise AssertionError(f"HTTP {status}: {data[:200]!r}")
        return json.loads(data)

    def close(self) -> None:
        pass


class StdioTransport:
    def __init__(self, cmd: str):
        self.p = subprocess.Popen(shlex.split(cmd), stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                  stderr=subprocess.DEVNULL, text=True)

    def send(self, msg: dict) -> Optional[dict]:
        assert self.p.stdin and self.p.stdout
        self.p.stdin.write(json.dumps(msg) + "\n")
        self.p.stdin.flush()
        if "id" not in msg:
            return None
        line = self.p.stdout.readline()
        if not line:
            raise AssertionError("server closed stdout")
        return json.loads(line)

    def close(self) -> None:
        try:
            assert self.p.stdin
            self.p.stdin.close()
            self.p.wait(timeout=5)
        except Exception:
            self.p.kill()


failures: list[str] = []
STRICT = False
_id = 0


def check(label: str, cond: bool, detail: str = "") -> None:
    print(("PASS " if cond else "FAIL ") + label + (f"  -- {detail}" if detail and not cond else ""))
    if not cond:
        failures.append(label)


def soft(label: str, cond: bool, detail: str = "") -> None:
    """Spec-recommended behaviour; reported as WARN, fails only with --strict."""
    if cond:
        print("PASS " + label)
    else:
        print("WARN " + label + (f"  -- {detail}" if detail else ""))
        if STRICT:
            failures.append(label)


def rpc(t, method: str, params: Optional[dict] = None) -> dict:
    global _id
    _id += 1
    resp = t.send({"jsonrpc": "2.0", "id": _id, "method": method, "params": params or {}})
    assert resp is not None
    return resp


def valid_schema(schema: Any) -> Optional[str]:
    """Return a problem description, or None if the inputSchema is acceptable."""
    if not isinstance(schema, dict) or schema.get("type") != "object":
        return "inputSchema.type must be 'object'"
    props = schema.get("properties", {})
    if not isinstance(props, dict):
        return "properties must be an object"
    for k, v in props.items():
        if not isinstance(v, dict) or not ("type" in v or "enum" in v or "oneOf" in v or "anyOf" in v):
            return f"property '{k}' needs a type"
    req = schema.get("required", [])
    if not isinstance(req, list) or any(r not in props for r in req):
        return "required must list declared properties"
    return None


def run(t) -> None:
    r = rpc(t, "initialize", {"protocolVersion": "2025-06-18", "capabilities": {},
                              "clientInfo": {"name": "conformance", "version": "1"}})
    res = r.get("result", {})
    check("initialize returns result", "result" in r, str(r))
    check("initialize protocolVersion is a known version",
          res.get("protocolVersion") in ("2025-06-18", "2025-03-26", "2024-11-05"), str(res.get("protocolVersion")))
    soft("initialize echoes supported client version", res.get("protocolVersion") == "2025-06-18",
         str(res.get("protocolVersion")))
    check("initialize serverInfo.name", bool(res.get("serverInfo", {}).get("name")))
    check("initialize capabilities.tools", "tools" in res.get("capabilities", {}))
    r = rpc(t, "initialize", {"protocolVersion": "1999-01-01", "capabilities": {}, "clientInfo": {}})
    check("initialize falls back on unknown version", bool(r.get("result", {}).get("protocolVersion")))
    t.send({"jsonrpc": "2.0", "method": "notifications/initialized"})
    check("notification accepted without response", True)

    r = rpc(t, "ping")
    check("ping returns {}", r.get("result") == {}, str(r))

    r = rpc(t, "tools/list")
    tools = r.get("result", {}).get("tools")
    check("tools/list returns a non-empty list", isinstance(tools, list) and len(tools) > 0, str(r)[:200])
    tools = tools or []
    names = [x.get("name") for x in tools]
    check("tool names are unique strings", all(isinstance(n, str) and n for n in names) and len(set(names)) == len(names))
    for tool in tools:
        n = tool.get("name")
        check(f"tool '{n}' has description", bool(tool.get("description")))
        problem = valid_schema(tool.get("inputSchema"))
        check(f"tool '{n}' inputSchema valid", problem is None, problem or "")

    r = rpc(t, "tools/call", {"name": "__no_such_tool__", "arguments": {}})
    res = r.get("result")
    ok = (res is not None and res.get("isError") is True
          and any(c.get("type") == "text" for c in res.get("content", []))) or "error" in r
    check("unknown tool yields isError result", ok, str(r)[:200])
    check("unknown tool uses isError (spec preference)", res is not None and res.get("isError") is True)

    r = rpc(t, "no/such/method")
    check("unknown method -> -32601", r.get("error", {}).get("code") == -32601, str(r))

    if isinstance(t, HttpTransport):
        s, _ = t.raw(b"{not json")
        soft("invalid JSON -> 400", s == 400, f"HTTP {s}")
        s, _ = t.raw(b"[]")
        soft("batch -> 400", s == 400, f"HTTP {s}")
        s, _ = t.raw(json.dumps({"jsonrpc": "2.0", "id": 1, "method": "ping"}).encode(),
                     {"Origin": "http://evil.example"})
        check("foreign Origin -> 403", s == 403, f"HTTP {s}")
        s, _ = t.raw(json.dumps({"jsonrpc": "2.0", "id": 1, "method": "ping"}).encode(),
                     {"Origin": "http://localhost:3000"})
        check("localhost Origin allowed", s == 200, f"HTTP {s}")
        s, _ = t.raw(b"", method="GET")
        soft("GET -> 405", s == 405, f"HTTP {s}")


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("url", nargs="?", help="Streamable HTTP endpoint, e.g. http://127.0.0.1:9101/mcp")
    ap.add_argument("--stdio", metavar="CMD", help="spawn CMD and speak newline-delimited JSON-RPC")
    ap.add_argument("--strict", action="store_true", help="treat WARN (transport strictness) as failures")
    ap.add_argument("--timeout", type=float, default=30.0)
    a = ap.parse_args()
    global STRICT
    STRICT = a.strict
    if bool(a.url) == bool(a.stdio):
        ap.error("give exactly one of URL or --stdio CMD")
    t = StdioTransport(a.stdio) if a.stdio else HttpTransport(a.url, a.timeout)
    try:
        run(t)
    except (AssertionError, OSError, ValueError) as exc:
        print(f"FAIL harness error: {exc}")
        failures.append("harness")
    finally:
        t.close()
    print(f"\n{len(failures)} failure(s)" if failures else "\nAll checks passed.")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
