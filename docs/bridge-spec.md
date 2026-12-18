# Bridge specification

Every bridge in this family (godot-mcp, blender-mcp, krita, audio, unity) exposes the same
MCP surface so agents drive any of them identically. `tests/conformance.py` checks it.

## Ports

| Bridge  | Transport                      | Port / endpoint                |
|---------|--------------------------------|--------------------------------|
| godot   | Streamable HTTP (in-editor)    | `http://127.0.0.1:9099/mcp`    |
| blender | Streamable HTTP (in-app)       | `http://127.0.0.1:9100/mcp`    |
| krita   | Streamable HTTP (in-app)       | `http://127.0.0.1:9101/mcp`    |
| audio   | stdio (optional HTTP flag)     | `http://127.0.0.1:9102/mcp`    |
| unity   | Streamable HTTP (in-editor/batch)| `http://127.0.0.1:9104/mcp`, next free up to 9119 |

New bridges take the next free port from 9099 upward. Ports are fixed, not random, so MCP
client configs stay static. A bridge that finds its port busy must log it and not start.

Exception: Unity runs one editor per project and per git worktree, so its editors take 9104
or the next free port up to 9119 and write `<project>/Library/UnityMcp/server.json`
(`port`, `url`, `pid`, `project`). Clients reach it through `unity/proxy/unity_mcp_proxy.py`
(stdio), which finds the editor for the session's project. A bridge must check that no
server answers on a port before binding it: `SO_REUSEADDR` on macOS (Mono) lets two
listeners share one port.

Ports 9190-9199 are reserved for temporary test servers (for example a snippet
harness on 9190). Test harnesses must never start throwaway servers on a bridge port.

## Transport (Streamable HTTP, stateless)

- `POST /mcp` with `Content-Type: application/json`, one JSON-RPC 2.0 object per request.
  `/mcp/` and `/` are tolerated. Batches are rejected with HTTP 400 / `-32600`.
- Requests (with `id`) get HTTP 200 and a JSON body (no SSE). Notifications and client
  responses (no `id`) get HTTP 202 with an empty body.
- `GET` and `DELETE` return 405. No sessions, no `Mcp-Session-Id`.
- (Conformance reports these transport-strictness items as WARN; `--strict` fails on them.)
- Bad JSON: HTTP 400, `{"error":{"code":-32700}}`. Wrong Content-Type: 415. Bad path: 404.
- Body limit 32 MiB. Request timeout is long (renders, exports): at least 600 s.
- MCP clients give up after about 60 s. A bridge whose calls can run longer should reply
  within 45 s with a job id and keep the result for a `get_job` tool (Unity does).

### stdio

Newline-delimited JSON-RPC on stdin/stdout, one message per line, no embedded newlines.
Logs go to stderr only. Same methods and result shapes as HTTP; notifications get no output.

## Methods

| Method       | Result                                                                                   |
|--------------|------------------------------------------------------------------------------------------|
| `initialize` | `protocolVersion` (echo the client's if one of 2025-06-18, 2025-03-26, 2024-11-05, else 2025-06-18), `capabilities: {tools: {listChanged: false}}`, `serverInfo {name, version}`, `instructions` |
| `ping`       | `{}`                                                                                     |
| `tools/list` | `{tools: [{name, description, inputSchema}]}`; each `inputSchema` is `{"type":"object", "properties": {...}}`, `required` optional list of declared properties |
| `tools/call` | `{content: [...], isError: bool}`                                                        |

Unknown method: JSON-RPC error `-32601`.

## Errors

- Protocol errors (bad method, malformed request): JSON-RPC `error` object with `code`/`message`.
- Tool failures, including **unknown tool names and bad arguments**, are normal results:
  `{"content":[{"type":"text","text":"..."}],"isError":true}`. Tracebacks of user code go in that
  text. Handlers must never let an exception escape as an HTTP 5xx or hang.

## Content blocks

- Text: `{"type":"text","text":"..."}`.
- Images: `{"type":"image","data":"<base64, no data: prefix>","mimeType":"image/png"}`.
  Keep images reasonably small (downscale to a `max_size` argument, default 1024 px).

## Main-thread execution rule

Host apps (Blender `bpy`, Krita API, Godot scene tree, Unity `UnityEditor`) are not thread-safe. The HTTP server may
run on a background thread, but every tool call must be queued and executed on the app's main
(UI) thread; the HTTP thread blocks on an event until the result is ready. Never touch the host
API from the server thread. A stopped server must release waiting requests with an error.

## Security

- Bind `127.0.0.1` only, never `0.0.0.0`.
- Origin check: requests with no `Origin` header are allowed (non-browser MCP clients); if present,
  its hostname must be `127.0.0.1`, `localhost` or `::1`, else HTTP 403. This blocks CSRF and DNS
  rebinding against code-execution tools.
- Bridges that run arbitrary code (`execute_python`) are trusted-local tools: no remote exposure.
- File-writing tools should document where they write; the audio bridge sandboxes paths to an
  allow-list of roots.

## Conformance

```
python3 tests/conformance.py http://127.0.0.1:9101/mcp
python3 tests/conformance.py --stdio "python3 audio/audio_mcp.py"
```
