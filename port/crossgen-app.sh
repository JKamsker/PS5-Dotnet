#!/bin/bash
# Compile a published app to ReadyToRun for the PS5 (freebsd-x64), from Git Bash:
#   port/crossgen-app.sh samples/web/out web      -> out/apps/web-r2r, then: python port/deploy.py app out/apps/web-r2r web
# Copies the app into out/apps/<name> (the container sees out/ only) and runs crossgen.sh app <name> there.
set -euo pipefail
src=$1
name=$2
here=$(cd "$(dirname "$0")" && pwd)
out=$(dirname "$here")/out/apps
rm -rf "${out:?}/$name"
mkdir -p "$out"
cp -r "$src" "$out/$name"
"$here/dock.sh" crossgen.sh app "$name"
