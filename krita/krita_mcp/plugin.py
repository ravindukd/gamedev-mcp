"""Krita extension: starts the HTTP server and pumps its job queue on the Qt main thread."""

from __future__ import annotations

import os

from krita import Extension
from PyQt5.QtCore import QTimer

from . import server

DEFAULT_PORT = 9101
PUMP_INTERVAL_MS = 15


class KritaMcpExtension(Extension):
    def __init__(self, parent):
        super().__init__(parent)
        self._timer: QTimer | None = None

    def setup(self):
        # setup() runs on the GUI thread, so this timer (and every tool call) does too.
        port = int(os.environ.get("KRITA_MCP_PORT", DEFAULT_PORT))
        try:
            server.start(port)
        except OSError as exc:
            print(f"[Krita MCP] Could not bind 127.0.0.1:{port}: {exc}")
            return
        self._timer = QTimer()
        self._timer.setInterval(PUMP_INTERVAL_MS)
        self._timer.timeout.connect(server.pump)
        self._timer.start()

    def createActions(self, window):
        pass
