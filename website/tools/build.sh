#!/usr/bin/env bash
# Builds the Ryn documentation site into website/_site/.
#
#   bash website/tools/build.sh            build the site
#   bash website/tools/build.sh --serve    build, then serve at http://localhost:8080
#
# Requires the .NET SDK pinned by global.json and Node.js >= 18 (used by the
# [RynCommand] capability-reference generator). docfx is pinned in the repository's
# .config/dotnet-tools.json and restored on demand. Any docfx warning (a broken link, a
# missing source generator) fails the build.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
WEBSITE_DIR="$(dirname "$SCRIPT_DIR")"
REPO_ROOT="$(dirname "$WEBSITE_DIR")"

# Machines that keep the SDK in ~/.dotnet (macOS without a global dotnet on PATH).
if ! command -v dotnet >/dev/null 2>&1 && [ -d "$HOME/.dotnet" ]; then
  export PATH="$HOME/.dotnet:$PATH"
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
NODE_MAJOR="$(node -p 'process.versions.node.split(".")[0]')"
if [ "$NODE_MAJOR" -lt 18 ]; then
  echo "error: Node.js >= 18 is required to generate the capability reference (found $(node --version))." >&2
  exit 1
fi

cd "$REPO_ROOT"

# docfx publishes every docs/ page but only links the ones in docs/toc.yml; fail fast when a
# new guide was added without a sidebar entry. docs/plan/ is internal and never published.
unlisted=""
while IFS= read -r page; do
  grep -qF "href: ${page#docs/}" docs/toc.yml || unlisted="$unlisted $page"
done < <(find docs -name '*.md' -not -path 'docs/plan/*' | sort)
if [ -n "$unlisted" ]; then
  echo "error: add these pages to docs/toc.yml:$unlisted" >&2
  exit 1
fi

dotnet tool restore

# docfx extracts API metadata with Roslyn but does not build the source generators; it loads
# them from their Release output. Without them every generated public type (the
# *CommandsRynExtensions registration methods, for example) is missing from the reference.
for generator in src/Ryn.Ipc.Generator/Ryn.Ipc.Generator.csproj src/Ryn.Callbacks.Generator/Ryn.Callbacks.Generator.csproj; do
  dotnet build "$generator" -c Release --nologo -v quiet
done

cd "$WEBSITE_DIR"

# Regenerated outputs: wipe so every build starts from a clean slate.
rm -rf _site api commands

node tools/scan-commands.mjs

dotnet docfx docfx.json --warningsAsErrors "$@"

echo
echo "Site built at $(pwd)/_site"
echo "Preview: (cd website && dotnet docfx serve _site)"
