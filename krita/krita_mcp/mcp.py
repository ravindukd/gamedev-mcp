"""JSON-RPC / MCP method handling. Runs on the Qt main thread."""

from __future__ import annotations

import traceback

from . import tools

SERVER_NAME = "krita-mcp-server"
SERVER_VERSION = "1.0.0"
SUPPORTED_PROTOCOLS = ("2025-06-18", "2025-03-26", "2024-11-05")

INSTRUCTIONS = (
    "Krita MCP: paint and inspect 2D game art in a live Krita session. "
    "new_document (texture/decal/ui_icon templates) -> execute_python to paint -> capture_canvas to look "
    "-> validate_texture -> export_preset / export_layers. Use power-of-two sizes and snake_case names "
    "with _albedo/_normal/_orm/_icon suffixes."
)


def error_response(req_id, code: int, message: str) -> dict:
    return {"jsonrpc": "2.0", "id": req_id, "error": {"code": code, "message": message}}


def _result(req_id, result: dict) -> dict:
    return {"jsonrpc": "2.0", "id": req_id, "result": result}


def handle_request(payload: dict) -> dict:
    req_id = payload.get("id")
    method = payload.get("method", "")
    params = payload.get("params") or {}

    if method == "initialize":
        requested = params.get("protocolVersion", "")
        version = requested if requested in SUPPORTED_PROTOCOLS else SUPPORTED_PROTOCOLS[0]
        return _result(req_id, {
            "protocolVersion": version,
            "capabilities": {"tools": {"listChanged": False}},
            "serverInfo": {"name": SERVER_NAME, "version": SERVER_VERSION},
            "instructions": INSTRUCTIONS,
        })
    if method == "ping":
        return _result(req_id, {})
    if method == "tools/list":
        return _result(req_id, {"tools": tools.definitions()})
    if method == "tools/call":
        name = params.get("name", "")
        args = params.get("arguments") or {}
        try:
            return _result(req_id, tools.call(name, args))
        except tools.ToolError as exc:
            return _result(req_id, tools.error(str(exc)))
        except Exception:
            return _result(req_id, tools.error(traceback.format_exc()))
    return error_response(req_id, -32601, f"Method not found: {method}")
