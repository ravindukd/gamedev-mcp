#!/usr/bin/env bash
# Run the Unity MCP server headless (batch mode) on a project, for agent batch jobs.
#
#   unity/scripts/serve_batch.sh <project> [--port N] [--nographics]
#
# Without --port (or UNITY_MCP_PORT) the editor takes 9104, or the next free port up to
# 9119; the port it got is in <project>/Library/UnityMcp/server.json.
#
# Uses the editor version in <project>/ProjectSettings/ProjectVersion.txt from Unity Hub's
# install folder, or $UNITY_EDITOR. The project must have the com.gamedev.unity-mcp package
# (unity/install.sh) and must not be open in another editor. Without --nographics,
# render_preview still works. Stop with the quit_editor tool, Ctrl+C or SIGTERM.
set -euo pipefail

PROJECT="${1:-}"
[[ -z "$PROJECT" || "$PROJECT" == -* ]] && { sed -n '2,10p' "$0"; exit 2; }
shift
PORT="${UNITY_MCP_PORT:-}"
EXTRA=()
while [[ $# -gt 0 ]]; do
  case "$1" in
    --port) PORT="$2"; shift 2 ;;
    --nographics) EXTRA+=(-nographics); shift ;;
    *) echo "Unknown option: $1" >&2; exit 2 ;;
  esac
done

PROJECT="$(cd "$PROJECT" && pwd)"
VERSION="$(sed -n 's/^m_EditorVersion: //p' "$PROJECT/ProjectSettings/ProjectVersion.txt" 2>/dev/null | tr -d '\r')"
if [[ -n "${UNITY_EDITOR:-}" ]]; then
  EDITOR_BIN="$UNITY_EDITOR"
elif [[ "$(uname)" == "Darwin" ]]; then
  EDITOR_BIN="/Applications/Unity/Hub/Editor/$VERSION/Unity.app/Contents/MacOS/Unity"
else
  EDITOR_BIN="$HOME/Unity/Hub/Editor/$VERSION/Editor/Unity"
fi
[[ -x "$EDITOR_BIN" ]] || { echo "Unity $VERSION not found at $EDITOR_BIN; set UNITY_EDITOR." >&2; exit 1; }
if [[ -f "$PROJECT/Temp/UnityLockfile" ]] && lsof "$PROJECT/Temp/UnityLockfile" >/dev/null 2>&1; then
  echo "$PROJECT is open in another Unity editor; close it or use that editor's server." >&2
  exit 1
fi

[[ -n "$PORT" ]] && EXTRA+=(-mcpPort "$PORT")
echo "Serving $PROJECT with Unity $VERSION on ${PORT:-the first free port 9104-9119} (see Library/UnityMcp/server.json)" >&2
exec "$EDITOR_BIN" -batchmode -projectPath "$PROJECT" -executeMethod UnityMcp.Batch.Serve \
  -logFile - "${EXTRA[@]+"${EXTRA[@]}"}"
