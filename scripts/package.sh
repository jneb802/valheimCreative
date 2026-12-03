#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PACKAGE_DIR="$ROOT/package"
PLUGIN_DIR="$PACKAGE_DIR/BepInEx/plugins/valheimCreative"
DIST_DIR="$ROOT/dist"
VERSION="$(python3 -c 'import json, sys; print(json.load(open(sys.argv[1]))["version_number"])' "$PACKAGE_DIR/manifest.json")"

dotnet build "$ROOT/valheimCreative.sln" -c Release
mkdir -p "$PLUGIN_DIR" "$DIST_DIR"
cp "$ROOT/bin/Release/valheimCreative.dll" "$PLUGIN_DIR/"
cp "$ROOT/bin/Release/valheimCreative.pdb" "$PLUGIN_DIR/"
cp "$ROOT/Client/bin/Release/valheimCreativeClient.dll" "$DIST_DIR/"
cp "$ROOT/Client/LICENSE" "$DIST_DIR/valheimCreativeClient.LICENSE"

(
  cd "$PACKAGE_DIR"
  zip -qr "$DIST_DIR/valheimCreative-$VERSION.zip" .
)

echo "$DIST_DIR/valheimCreative-$VERSION.zip"
