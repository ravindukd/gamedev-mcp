"""Streamable-HTTP MCP transport for Krita.

The HTTP server runs on a background thread, but the Krita API is only safe on
the Qt main thread. Each request is queued as a Job; a QTimer on the main thread drains
the queue via `pump()` and the HTTP thread waits for the result.
"""

from __future__ import annotations

import json
import queue
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import urlparse

from . import mcp

REQUEST_TIMEOUT_S = 600.0  # renders can be slow
MAX_BODY_BYTES = 32 * 1024 * 1024
LOCAL_HOSTS = {"127.0.0.1", "localhost", "::1", "[::1]"}


class Job:
    def __init__(self, payload: dict):
        self.payload = payload
        self.result: dict | None = None
        self.done = threading.Event()


_jobs: "queue.Queue[Job]" = queue.Queue()
_server: ThreadingHTTPServer | None = None
_thread: threading.Thread | None = None


def _origin_allowed(origin: str | None) -> bool:
    # Non-browser MCP clients send no Origin. Browsers always do, so rejecting
    # non-local origins blocks CSRF / DNS-rebinding attacks on execute_python.
    if not origin:
        return True
    try:
        host = urlparse(origin).hostname or ""
    except ValueError:
        return False
    return host in LOCAL_HOSTS


class _Handler(BaseHTTPRequestHandler):
    server_version = "krita-mcp"
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *args):  # keep Krita's console quiet
        pass

    def _send(self, status: int, body: dict | None = None):
        data = json.dumps(body).encode("utf-8") if body is not None else b""
        self.send_response(status)
        if body is not None:
            self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Connection", "close")
        self.end_headers()
        if data:
            self.wfile.write(data)

    def do_GET(self):
        # No server-initiated SSE stream; spec-compliant answer for GET.
        self._send(405, {"error": "Use POST for MCP requests."})

    def do_DELETE(self):
        self._send(405, {"error": "Sessions are not used."})

    def do_POST(self):
        if not _origin_allowed(self.headers.get("Origin")):
            self._send(403, {"error": "Forbidden origin."})
            return
        ctype = (self.headers.get("Content-Type") or "").split(";")[0].strip().lower()
        if ctype != "application/json":
            self._send(415, {"error": "Content-Type must be application/json."})
            return
        if urlparse(self.path).path.rstrip("/") not in ("/mcp", ""):
            self._send(404, {"error": "Not found. Endpoint is /mcp."})
            return

        length = int(self.headers.get("Content-Length") or 0)
        if length <= 0 or length > MAX_BODY_BYTES:
            self._send(400, mcp.error_response(None, -32600, "Missing or oversized body."))
            return
        try:
            payload = json.loads(self.rfile.read(length).decode("utf-8"))
        except (ValueError, UnicodeDecodeError):
            self._send(400, mcp.error_response(None, -32700, "Parse error: invalid JSON."))
            return

        if isinstance(payload, list):
            self._send(400, mcp.error_response(None, -32600, "Batch requests are not supported."))
            return
        if not isinstance(payload, dict):
            self._send(400, mcp.error_response(None, -32600, "Invalid request."))
            return

        # Notifications and responses carry no id: acknowledge without a body.
        if "id" not in payload:
            self._send(202)
            return

        job = Job(payload)
        _jobs.put(job)
        if not job.done.wait(REQUEST_TIMEOUT_S):
            self._send(504, mcp.error_response(payload.get("id"), -32000, "Timed out waiting for Krita's main thread."))
            return
        self._send(200, job.result)


def pump(max_jobs: int = 8) -> int:
    """Run queued jobs on the calling (main) thread. Returns jobs processed."""
    processed = 0
    while processed < max_jobs:
        try:
            job = _jobs.get_nowait()
        except queue.Empty:
            break
        try:
            job.result = mcp.handle_request(job.payload)
        except Exception as exc:  # never leave the HTTP thread hanging
            job.result = mcp.error_response(job.payload.get("id"), -32603, f"Internal error: {exc!r}")
        finally:
            job.done.set()
        processed += 1
    return processed


def start(port: int) -> None:
    global _server, _thread
    if _server is not None:
        return
    _server = ThreadingHTTPServer(("127.0.0.1", port), _Handler)
    _server.daemon_threads = True
    _thread = threading.Thread(target=_server.serve_forever, name="krita-mcp-http", daemon=True)
    _thread.start()
    print(f"[Krita MCP] Server listening on http://127.0.0.1:{port}/mcp")


def stop() -> None:
    global _server, _thread
    if _server is None:
        return
    _server.shutdown()
    _server.server_close()
    _server = None
    _thread = None
    # Release anyone still waiting.
    while True:
        try:
            job = _jobs.get_nowait()
        except queue.Empty:
            break
        job.result = mcp.error_response(job.payload.get("id"), -32000, "Server stopped.")
        job.done.set()
    print("[Krita MCP] Server stopped.")


def is_running() -> bool:
    return _server is not None
