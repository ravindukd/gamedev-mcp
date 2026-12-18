"""Krita MCP: embedded, stdlib-only Streamable HTTP MCP server on 127.0.0.1:9101."""

from krita import Krita

from .plugin import KritaMcpExtension

Krita.instance().addExtension(KritaMcpExtension(Krita.instance()))
