# gamedev-mcp

Embedded MCP bridges for game-dev desktop apps (Krita, Unity, audio pipeline) plus installers that wire them, and the sibling [blender-mcp](https://github.com/ravindukd/blender-mcp) bridge, into any MCP client.

## Bridge spec and conformance

See [docs/bridge-spec.md](docs/bridge-spec.md). Check any bridge with:

```
python3 tests/conformance.py http://127.0.0.1:9101/mcp      # HTTP bridge
python3 tests/conformance.py --stdio "python3 audio/audio_mcp.py"
```

Ports: godot 9099, blender 9100, krita 9101, audio 9102 (optional HTTP), unity 9104. Temporary test servers use 9190-9199.

## Bridges in this repo

- [unity/](unity/README.md): Unity 6 Editor, interactive or headless batch mode. C# scripting, scene/object inspection, Inspector-style property edits, asset import (glTF via glTFast), prefabs, scenes, packages, previews and Play mode. Install with `unity/install.sh <project>`.

## License

MIT, see [LICENSE](LICENSE).
