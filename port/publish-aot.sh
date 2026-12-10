#!/bin/bash
# Publish a project as a NativeAOT PS5 payload, from Git Bash:
#   port/publish-aot.sh samples/hello hello      -> out/apps/hello-aot/hello.elf (+ content files)
# Then: python port/deploy.py aot out/apps/hello-aot hello  (uploads, writes the config) and deploy.py run-aot hello.
# Needs the AOT runtime once: port/dock.sh build-aot.sh. Extra arguments go to dotnet publish (-p:...).
# The project folder is copied to out/aot-src/<name> (the container sees out/ only). If its project files reference
# "../" (sibling projects, shared sources such as ../other/File.cs), its parent folder is copied instead, so those
# keep working; nothing above that is visible. bin/, obj/, out/ and node_modules/ are left out.
set -euo pipefail
src=$1
name=$2
# The name becomes file and folder names here and on the console.
[[ "$name" =~ ^[A-Za-z0-9][A-Za-z0-9._-]*$ ]] || { echo "invalid app name: $name" >&2; exit 1; }
here=$(cd "$(dirname "$0")" && pwd)
src=$(cd "$src" && pwd)
if grep -qE '\.\.[\\/]' "$src"/*.csproj "$src"/*.props "$src"/*.targets 2>/dev/null; then
    parent=$(dirname "$src")
    sub=$(basename "$src")
else
    parent=$src
    sub=.
fi
dst=$(dirname "$here")/out/aot-src/$name
rm -rf "${dst:?}"
mkdir -p "$dst"
tar -C "$parent" --exclude=bin --exclude=obj --exclude=out --exclude=node_modules -cf - . | tar -C "$dst" -xf -
"$here/dock.sh" aot/publish.sh "$name" "$sub" "${@:3}"
