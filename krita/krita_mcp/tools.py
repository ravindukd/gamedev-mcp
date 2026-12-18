"""MCP tool definitions and implementations. Every function runs on Krita's Qt main thread."""

from __future__ import annotations

import base64
import contextlib
import io
import json
import os
import traceback
from typing import Any, Callable

from krita import InfoObject, Krita
from PyQt5.QtCore import QBuffer, QByteArray, QIODevice, Qt
from PyQt5.QtGui import QImage


class ToolError(Exception):
    """Expected, user-facing failure (bad argument, no document...)."""


def text(msg: str, is_error: bool = False) -> dict:
    return {"content": [{"type": "text", "text": msg}], "isError": is_error}


def error(msg: str) -> dict:
    return text(msg, is_error=True)


# Template presets for new_document: (width, height, default name)
TEMPLATES: dict[str, tuple[int, int, str]] = {
    "texture": (1024, 1024, "new_texture_albedo"),
    "decal": (512, 512, "new_decal_albedo"),
    "ui_icon": (128, 128, "new_icon"),
}

_DEFINITIONS: list[dict] = [
    {
        "name": "execute_python",
        "description": (
            "Run Python inside Krita. Pre-defined: `krita` (Krita.instance()), `doc` (active document or None, "
            "refreshed every call), `Krita`, `InfoObject`. print() output is returned; assign to `result` to "
            "return a value. Globals persist between calls unless fresh=true. Call doc.refreshProjection() "
            "after pixel edits."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "code": {"type": "string", "description": "Python source to execute."},
                "fresh": {"type": "boolean", "description": "Start from an empty namespace. Default false."},
            },
            "required": ["code"],
        },
    },
    {
        "name": "get_document_info",
        "description": "Active document: name, file, size, resolution, color model/depth/profile, and the layer tree "
                       "(name, type, visible, opacity 0-255, blend mode, locked, bounds).",
        "inputSchema": {"type": "object", "properties": {}},
    },
    {
        "name": "capture_canvas",
        "description": "Render the active document's projection (all visible layers) and return it as a PNG image.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "max_size": {"type": "integer", "description": "Downscale so the longest side is at most this many pixels. Default 1024; 0 = full size."},
            },
        },
    },
    {
        "name": "export_layers",
        "description": "Export layers of the active document as individual PNG files into a directory (alpha preserved).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "directory": {"type": "string", "description": "Output directory (created if missing)."},
                "layers": {"type": "array", "items": {"type": "string"}, "description": "Layer names to export. Omit for all paint layers."},
                "prefix": {"type": "string", "description": "Optional filename prefix."},
            },
            "required": ["directory"],
        },
    },
    {
        "name": "new_document",
        "description": "Create and open a new document, optionally from a game-art template: texture (1024^2), decal "
                       "(512^2), ui_icon (128^2). Templates use a transparent background and snake_case default names.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "template": {"type": "string", "enum": sorted(TEMPLATES), "description": "Optional preset; width/height override its size."},
                "width": {"type": "integer"},
                "height": {"type": "integer"},
                "name": {"type": "string"},
                "color_model": {"type": "string", "enum": ["RGBA", "GRAYA", "CMYKA", "LABA", "XYZA"], "description": "Default RGBA."},
                "color_depth": {"type": "string", "enum": ["U8", "U16", "F16", "F32"], "description": "Default U8."},
                "profile": {"type": "string", "description": "Color profile name. Default: Krita's default for the model (sRGB)."},
                "resolution": {"type": "number", "description": "DPI. Default 72."},
            },
        },
    },
]

_extra_handlers: dict[str, Callable[[dict], dict]] = {}
_extra_definitions: list[dict] = []


def register(defn: dict, handler: Callable[[dict], dict]) -> None:
    _extra_definitions.append(defn)
    _extra_handlers[defn["name"]] = handler


def definitions() -> list[dict]:
    return _DEFINITIONS + _extra_definitions


# --------------------------------------------------------------------------- #
# Helpers
# --------------------------------------------------------------------------- #

def _app():
    return Krita.instance()


def active_doc():
    doc = _app().activeDocument()
    if doc is None:
        raise ToolError("No active document. Use new_document first.")
    return doc


def png_block(image: QImage, max_size: int = 1024) -> dict:
    if max_size and max(image.width(), image.height()) > max_size:
        image = image.scaled(max_size, max_size, Qt.KeepAspectRatio, Qt.SmoothTransformation)
    ba = QByteArray()
    buf = QBuffer(ba)
    buf.open(QIODevice.WriteOnly)
    image.save(buf, "PNG")
    buf.close()
    return {"type": "image", "data": base64.b64encode(bytes(ba)).decode("ascii"), "mimeType": "image/png"}


def projection_image(doc) -> QImage:
    doc.refreshProjection()
    img = doc.projection(0, 0, doc.width(), doc.height())
    return img


def _bounds(node) -> list[int]:
    b = node.bounds()
    return [b.x(), b.y(), b.width(), b.height()]


def layer_tree(node) -> list[dict]:
    out = []
    for child in node.childNodes():
        entry: dict[str, Any] = {
            "name": child.name(),
            "type": child.type(),
            "visible": child.visible(),
            "opacity": child.opacity(),
            "blend_mode": child.blendingMode(),
            "locked": child.locked(),
            "bounds": _bounds(child),
        }
        kids = child.childNodes()
        if kids:
            entry["children"] = layer_tree(child)
        out.append(entry)
    return out


def doc_summary(doc) -> dict:
    return {
        "name": doc.name(),
        "file": doc.fileName() or "(unsaved)",
        "width": doc.width(),
        "height": doc.height(),
        "resolution_dpi": doc.resolution(),
        "color_model": doc.colorModel(),
        "color_depth": doc.colorDepth(),
        "color_profile": doc.colorProfile(),
        "modified": doc.modified(),
        "layers": layer_tree(doc.rootNode()),
    }


# --------------------------------------------------------------------------- #
# Tools
# --------------------------------------------------------------------------- #

_exec_globals: dict[str, Any] = {}


def _fresh_globals() -> dict[str, Any]:
    import math
    return {"__name__": "krita_mcp_exec", "Krita": Krita, "InfoObject": InfoObject, "krita": _app(), "math": math,
            "os": os, "doc": None, "result": None}


def _execute_python(args: dict) -> dict:
    global _exec_globals
    code = args.get("code") or ""
    if not code.strip():
        raise ToolError("Missing required parameter 'code'.")
    if args.get("fresh") or not _exec_globals:
        _exec_globals = _fresh_globals()
    _exec_globals["krita"] = _app()
    _exec_globals["doc"] = _app().activeDocument()
    _exec_globals["result"] = None

    out = io.StringIO()
    try:
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(out):
            exec(compile(code, "<mcp>", "exec"), _exec_globals)
    except Exception:
        return error(out.getvalue() + traceback.format_exc())

    parts = []
    printed = out.getvalue()
    if printed:
        parts.append(printed.rstrip())
    if _exec_globals.get("result") is not None:
        parts.append(f"result: {_exec_globals['result']!r}")
    return text("\n".join(parts) if parts else "OK (no output).")


def _get_document_info(args: dict) -> dict:
    return text(json.dumps(doc_summary(active_doc()), indent=2))


def _capture_canvas(args: dict) -> dict:
    doc = active_doc()
    max_size = int(args.get("max_size", 1024) or 0)
    img = projection_image(doc)
    if img.isNull():
        raise ToolError("Projection is empty.")
    return {"content": [png_block(img, max_size),
                        {"type": "text", "text": f"{doc.name()}: {doc.width()}x{doc.height()} px"}], "isError": False}


def _walk_paint_layers(node):
    for child in node.childNodes():
        if child.type() == "grouplayer":
            yield from _walk_paint_layers(child)
        elif child.type() in ("paintlayer", "filelayer", "vectorlayer", "clonelayer"):
            yield child


def _safe_filename(name: str) -> str:
    return "".join(c if c.isalnum() or c in "-_." else "_" for c in name) or "layer"


def _export_layers(args: dict) -> dict:
    doc = active_doc()
    directory = os.path.abspath(os.path.expanduser(args.get("directory") or ""))
    if not args.get("directory"):
        raise ToolError("Missing required parameter 'directory'.")
    os.makedirs(directory, exist_ok=True)
    wanted = args.get("layers")
    prefix = args.get("prefix") or ""
    exported, missing = [], []
    layers = list(_walk_paint_layers(doc.rootNode()))
    if wanted:
        by_name = {l.name(): l for l in layers}
        missing = [w for w in wanted if w not in by_name]
        layers = [by_name[w] for w in wanted if w in by_name]
    batch = doc.batchmode()
    doc.setBatchmode(True)
    try:
        for layer in layers:
            path = os.path.join(directory, f"{prefix}{_safe_filename(layer.name())}.png")
            info = InfoObject()
            info.setProperty("alpha", True)
            info.setProperty("compression", 6)
            info.setProperty("forceSRGB", False)
            info.setProperty("indexed", False)
            info.setProperty("interlaced", False)
            info.setProperty("saveSRGBProfile", False)
            info.setProperty("transparencyFillcolor", [255, 255, 255])
            b = layer.bounds()
            ok = layer.save(path, doc.resolution() / 72.0, doc.resolution() / 72.0, info, b if not b.isEmpty() else doc.bounds())
            if ok and os.path.exists(path):
                exported.append(path)
            else:
                missing.append(layer.name())
    finally:
        doc.setBatchmode(batch)
    msg = f"Exported {len(exported)} layer(s):\n" + "\n".join(exported)
    if missing:
        msg += "\nNot exported / not found: " + ", ".join(missing)
    return text(msg, is_error=not exported)


def _new_document(args: dict) -> dict:
    tpl = args.get("template")
    if tpl and tpl not in TEMPLATES:
        raise ToolError(f"Unknown template '{tpl}'. Use one of: {', '.join(sorted(TEMPLATES))}.")
    tw, th, tname = TEMPLATES.get(tpl, (1024, 1024, "untitled"))
    width = int(args.get("width") or tw)
    height = int(args.get("height") or th)
    if not (1 <= width <= 16384 and 1 <= height <= 16384):
        raise ToolError("width/height must be 1..16384.")
    name = args.get("name") or tname
    model = args.get("color_model") or "RGBA"
    depth = args.get("color_depth") or "U8"
    profile = args.get("profile") or ""
    app = _app()
    doc = app.createDocument(width, height, name, model, depth, profile, float(args.get("resolution") or 72.0))
    if doc is None:
        raise ToolError("Krita could not create the document (check color model/depth/profile combination).")
    window = app.activeWindow()
    if window is not None:
        window.addView(doc)
    app.setActiveDocument(doc)
    doc.setBatchmode(True)
    doc.refreshProjection()
    return text(json.dumps(doc_summary(doc), indent=2))


_HANDLERS: dict[str, Callable[[dict], dict]] = {
    "execute_python": _execute_python,
    "get_document_info": _get_document_info,
    "capture_canvas": _capture_canvas,
    "export_layers": _export_layers,
    "new_document": _new_document,
}


def call(name: str, args: dict) -> dict:
    handler = _HANDLERS.get(name) or _extra_handlers.get(name)
    if handler is None:
        raise ToolError(f"Unknown tool: {name}")
    return handler(args)
