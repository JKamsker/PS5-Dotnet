#!/bin/bash
# Run a port script in the ps5-dotnet-port container, from Git Bash on Windows:
#   port/dock.sh stage.sh            (or build-clr.sh, build-managed.sh, ninja-k.sh <targets>, bash for a shell)
#
# The build itself runs in the docker volume ps5-dotnet-work (/work, a Linux filesystem). Windows bind mounts are
# slow, so the runtime sources are not synced wholesale: git (fast on the Windows side) lists the files that differ
# from the checked-out tag, and only those cross the mount (see sync.sh). SYNC_FULL=1 copies the whole tree instead,
# needed once for a fresh volume or after changing the runtime checkout.
set -euo pipefail
port=$(cd "$(dirname "$0")" && pwd -W)
repo=$(dirname "$port")

# Changed and untracked files relative to runtime/; deleted files are skipped (rsync needs a source file).
git -C "$port/runtime" status --porcelain --untracked-files=all --no-renames \
    | grep -v '^ D\|^D ' | cut -c4- > "$port/.sync-list"

args=(bash "/src/$1")
[ "$1" = bash ] && args=(bash)
shift
exec env MSYS_NO_PATHCONV=1 docker run --rm ${DOCK_TTY:+-it} \
    -e SYNC_FULL="${SYNC_FULL:-0}" \
    -e FLAVOR="${FLAVOR:-Checked}" \
    -v "$port:/src:ro" -v "$repo/out:/out" -v ps5-dotnet-work:/work \
    ps5-dotnet-port "${args[@]}" "$@"
