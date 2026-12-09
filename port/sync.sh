#!/bin/sh
# Bring the build copy of the runtime (/work/runtime, in the docker volume) up to date with the Windows-side
# source tree (/src/runtime, a slow bind mount). Build artifacts stay in the volume.
#
# Normal case: copy only the files listed in /src/.sync-list (written by dock.sh from git status), plus the files
# listed last time, so a file reverted to upstream is copied back too. A full sync scans ~80k files over the mount
# (~80 s); it runs when SYNC_FULL=1, when there is no list, or when the volume has no runtime yet.
set -e
src=/src/runtime
dst=/work/runtime
prev=/work/.sync-list.prev

if [ "${SYNC_FULL:-0}" = 1 ] || [ ! -f /src/.sync-list ] || [ ! -d "$dst/src" ]; then
    echo "sync: full"
    rsync -a --delete --exclude /artifacts --exclude /.dotnet --exclude /.packages --exclude /.tools "$src/" "$dst/"
else
    list=$(mktemp)
    cat /src/.sync-list "$prev" 2>/dev/null | sort -u | while read -r f; do
        [ -f "$src/$f" ] && printf '%s\n' "$f"
    done > "$list"
    echo "sync: $(wc -l < "$list") changed files"
    rsync -a --files-from="$list" "$src/" "$dst/"
    rm -f "$list"
fi
cp /src/.sync-list "$prev" 2>/dev/null || true
