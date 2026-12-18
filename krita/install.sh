#!/usr/bin/env bash
# Symlink the Krita MCP plugin into Krita's pykrita folder and enable it in kritarc.
# Usage: krita/install.sh      (quit Krita first; it rewrites kritarc on exit)
set -euo pipefail

REPO="$(cd "$(dirname "$0")" && pwd)"
case "$(uname)" in
  Darwin)
    PYKRITA="$HOME/Library/Application Support/krita/pykrita"
    KRITARC="$HOME/Library/Preferences/kritarc" ;;
  *)
    PYKRITA="${XDG_DATA_HOME:-$HOME/.local/share}/krita/pykrita"
    KRITARC="${XDG_CONFIG_HOME:-$HOME/.config}/kritarc" ;;
esac

if pgrep -xi krita >/dev/null 2>&1; then
  echo "Krita is running; quit it first so it does not overwrite kritarc." >&2
  exit 1
fi

mkdir -p "$PYKRITA"
ln -sfn "$REPO/krita_mcp" "$PYKRITA/krita_mcp"
ln -sfn "$REPO/krita_mcp.desktop" "$PYKRITA/krita_mcp.desktop"
echo "Linked $PYKRITA/krita_mcp{,.desktop} -> $REPO"

touch "$KRITARC"
python3 - "$KRITARC" <<'PY'
import sys
path, key = sys.argv[1], "enable_krita_mcp=true"
lines = open(path, encoding="utf-8").read().splitlines()
out, in_python, done = [], False, False
for line in lines:
    stripped = line.strip()
    if stripped.startswith("["):
        if in_python and not done:
            out.append(key); done = True
        in_python = stripped == "[python]"
    if in_python and stripped.startswith("enable_krita_mcp="):
        line, done = key, True
    out.append(line)
if in_python and not done:
    out.append(key); done = True
if not done:
    out += ["", "[python]", key]
open(path, "w", encoding="utf-8").write("\n".join(out) + "\n")
print(f"Enabled plugin in {path} ([python] {key})")
PY
echo "Done. Open Krita; the server auto-starts at http://127.0.0.1:9101/mcp"
