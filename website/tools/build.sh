#!/usr/bin/env bash
# Builds the Ryn documentation site into website/_site/.
#
#   bash website/tools/build.sh            build the site
#   bash website/tools/build.sh --serve    build, then serve at http://localhost:8080
#
# Requires the .NET SDK pinned by global.json and Node.js >= 18 (used by the
# [RynCommand] capability-reference generator). docfx is installed on demand.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
WEBSITE_DIR="$(dirname "$SCRIPT_DIR")"

# Machines that keep the SDK in ~/.dotnet (macOS without a global dotnet on PATH).
if ! command -v dotnet >/dev/null 2>&1 && [ -d "$HOME/.dotnet" ]; then
  export PATH="$HOME/.dotnet:$HOME/.dotnet/tools:$PATH"
  export DOTNET_ROOT="$HOME/.dotnet"
fi

if ! command -v dotnet >/dev/null 2>&1; then
  echo "error: dotnet is not on PATH. Install the .NET SDK (see CONTRIBUTING.md)." >&2
  exit 1
fi
if ! command -v node >/dev/null 2>&1; then
  echo "error: node is not on PATH. Node.js >= 18 is required to generate the capability reference." >&2
  exit 1
fi

DOCFX_VERSION="${DOCFX_VERSION:-2.82.0}"
if ! command -v docfx >/dev/null 2>&1; then
  echo "Installing docfx ${DOCFX_VERSION}..."
  dotnet tool install -g docfx --version "$DOCFX_VERSION"
fi

cd "$WEBSITE_DIR"

# Regenerated outputs: wipe so every build starts from a clean slate.
rm -rf _site api commands

node tools/scan-commands.mjs

docfx docfx.json "$@"

echo
echo "Site built at $(pwd)/_site"
echo "Preview: docfx serve _site"
