#!/usr/bin/env bash
# Add the Unity MCP bridge package to a Unity project and print the MCP client config.
#
#   unity/install.sh <unity-project>               # add package + print MCP config
#   unity/install.sh <unity-project> --uninstall   # remove the package from the project
#   unity/install.sh --register-only               # only print the MCP config
#   unity/install.sh ... --http                    # print the plain HTTP URL instead of the proxy
#
# The config it prints runs unity/proxy/unity_mcp_proxy.py (stdio) as the 'unity' server: it
# finds the editor for each session's project (worktrees too), waits through domain reloads
# and always connects.
#
# Adds "com.gamedev.unity-mcp": "file:<this checkout>/unity/com.gamedev.unity-mcp" to the
# project's Packages/manifest.json, so edits here reach the project on the next refresh.
# Unity resolves the package the next time the project gets focus (or on open).
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PKG_DIR="$HERE/com.gamedev.unity-mcp"
PKG_NAME="com.gamedev.unity-mcp"
PORT="${UNITY_MCP_PORT:-9104}"
PROJECT=""
UNINSTALL=0
REGISTER=1
PACKAGE=1
HTTP=0

while [[ $# -gt 0 ]]; do
  case "$1" in
    --uninstall) UNINSTALL=1; shift ;;
    --register-only) PACKAGE=0; shift ;;
    --no-register) REGISTER=0; shift ;;
    --http) HTTP=1; shift ;;
    -h|--help) sed -n '2,16p' "$0"; exit 0 ;;
    -*) echo "Unknown option: $1" >&2; exit 2 ;;
    *) PROJECT="$1"; shift ;;
  esac
done

if [[ $PACKAGE -eq 1 ]]; then
  [[ -n "$PROJECT" ]] || { sed -n '2,11p' "$0"; exit 2; }
  MANIFEST="$PROJECT/Packages/manifest.json"
  [[ -f "$MANIFEST" ]] || { echo "No Unity project at $PROJECT (missing Packages/manifest.json)." >&2; exit 1; }
  python3 - "$MANIFEST" "$PKG_NAME" "file:$PKG_DIR" "$UNINSTALL" <<'PY'
import json, sys
path, name, ref, uninstall = sys.argv[1], sys.argv[2], sys.argv[3], sys.argv[4] == "1"
with open(path) as f:
    manifest = json.load(f)
deps = manifest.setdefault("dependencies", {})
if uninstall:
    if deps.pop(name, None) is None:
        print(f"{name} was not in {path}")
    else:
        print(f"Removed {name} from {path}")
elif deps.get(name) == ref:
    print(f"{name} already points at {ref[5:]}")
else:
    deps[name] = ref
    print(f"Added {name} -> {ref[5:]} to {path}")
with open(path, "w") as f:
    json.dump(manifest, f, indent=2)
    f.write("\n")
PY
  [[ $UNINSTALL -eq 1 ]] && exit 0
  VERSION="$(sed -n 's/^m_EditorVersion: //p' "$PROJECT/ProjectSettings/ProjectVersion.txt" 2>/dev/null | tr -d '\r')"
  case "$VERSION" in
    6000.*|"") ;;
    *) echo "WARNING: $PROJECT uses Unity $VERSION; the bridge targets Unity 6 (6000.0+)." >&2 ;;
  esac
fi

if [[ $REGISTER -eq 1 ]]; then
  PROXY="$HERE/proxy/unity_mcp_proxy.py"
  echo
  echo "Add this to your MCP client's config:"
  if [[ $HTTP -eq 1 ]]; then
    printf '{ "mcpServers": { "unity": { "url": "http://127.0.0.1:%s/mcp" } } }\n' "$PORT"
  else
    printf '{ "mcpServers": { "unity": { "command": "python3", "args": ["%s"] } } }\n' "$PROXY"
  fi
fi

cat <<EOF

Done. Open the project in Unity 6: the server starts on port 9104, or the next free one up to 9119
when another editor holds it (the port is in <project>/Library/UnityMcp/server.json).
(Tools > MCP to start/stop or turn off autostart; UNITY_MCP_AUTOSTART=0 disables it).
Headless:  "$HERE/scripts/serve_batch.sh" <project> [--port N]
Check it:  python3 "$(dirname "$HERE")/tests/conformance.py" http://127.0.0.1:$PORT/mcp
EOF
