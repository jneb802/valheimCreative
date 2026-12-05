#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PACKAGE_DIR="$(mktemp -d)"
trap 'rm -rf "$PACKAGE_DIR"' EXIT
cp -R "$ROOT/package/." "$PACKAGE_DIR/"
PLUGIN_DIR="$PACKAGE_DIR/BepInEx/plugins/valheimCreative"
DIST_DIR="${1:-$ROOT/dist}"
mkdir -p "$DIST_DIR"
DIST_DIR="$(cd "$DIST_DIR" && pwd)"
VERSION="$(python3 -c 'import json, sys; print(json.load(open(sys.argv[1]))["version_number"])' "$PACKAGE_DIR/manifest.json")"

dotnet build "$ROOT/valheimCreative.sln" -c Release
mkdir -p "$PLUGIN_DIR"
cp "$ROOT/bin/Release/valheimCreative.dll" "$PLUGIN_DIR/"
cp "$ROOT/bin/Release/valheimCreative.pdb" "$PLUGIN_DIR/"
cp "$ROOT/Client/bin/Release/valheimCreativeClient.dll" "$DIST_DIR/"
cp "$ROOT/Client/LICENSE" "$DIST_DIR/valheimCreativeClient.LICENSE"

(
  cd "$PACKAGE_DIR"
  zip -qr "$PACKAGE_DIR.server.zip" .
  mv "$PACKAGE_DIR.server.zip" "$DIST_DIR/valheimCreative-$VERSION.zip"
  cp "$DIST_DIR/valheimCreativeClient.dll" "$PLUGIN_DIR/"
  cp "$DIST_DIR/valheimCreativeClient.LICENSE" "$PLUGIN_DIR/"
  python3 - <<'PY'
import json
from pathlib import Path

path = Path("manifest.json")
manifest = json.loads(path.read_text())
manifest.update(
    name="valheimCreativeLocal",
    description="Load blueprints on off-map terrain in private local Valheim worlds.",
    dependencies=[
        "denikson-BepInExPack_Valheim-5.4.2360",
        "ValheimModding-JsonDotNET-13.0.3",
        "JereKuusela-Expand_World_Data-1.84.0",
        "JereKuusela-Expand_World_Prefabs-1.70.0",
    ],
)
path.write_text(json.dumps(manifest, indent=2) + "\n")
PY
  zip -qr "$PACKAGE_DIR.local.zip" .
  mv "$PACKAGE_DIR.local.zip" "$DIST_DIR/valheimCreative-local-$VERSION.zip"
)

echo "$DIST_DIR/valheimCreative-$VERSION.zip"
echo "$DIST_DIR/valheimCreative-local-$VERSION.zip"
