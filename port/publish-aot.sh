#!/bin/bash
# Publish a project as a NativeAOT PS5 payload, from Git Bash:
#   port/publish-aot.sh samples/hello hello      -> out/apps/hello-aot/hello.elf (+ content files)
# Then: python port/deploy.py aot out/apps/hello-aot hello  (uploads, writes the config) and deploy.py run-aot hello.
# Needs the AOT runtime once: port/dock.sh build-aot.sh. Extra arguments go to dotnet publish (-p:...).
# The project folder is copied to out/aot-src/<name> (the container sees out/ only); ProjectReferences outside it
# are not supported.
set -euo pipefail
src=$1
name=$2
# The name becomes file and folder names here and on the console.
[[ "$name" =~ ^[A-Za-z0-9][A-Za-z0-9._-]*$ ]] || { echo "invalid app name: $name" >&2; exit 1; }
here=$(cd "$(dirname "$0")" && pwd)
dst=$(dirname "$here")/out/aot-src/$name
rm -rf "${dst:?}"
mkdir -p "$dst"
tar -C "$src" --exclude=./bin --exclude=./obj --exclude=./out -cf - . | tar -C "$dst" -xf -
"$here/dock.sh" aot/publish.sh "$name" "${@:3}"
