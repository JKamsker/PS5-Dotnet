#!/bin/bash
# Compile the framework and ASP.NET Core to ReadyToRun for freebsd-x64 (run in the container: port/dock.sh crossgen.sh).
# port/dock.sh crossgen.sh app <name> compiles an app instead: out/apps/<name> -> out/apps/<name>-r2r (all .dll files,
# subfolders such as plugins/ included; other files are copied). port/crossgen-app.sh does the copying around it.
#   /out/dotnet/shared-r2r      framework libraries + Checked CoreLib   (deploy.py r2r -> /data/dotnet/shared-r2r)
#   /out/dotnet/aspnetcore-r2r  ASP.NET Core (input: /out/dotnet/aspnetcore, Linux R2R; crossgen2 recompiles its IL)
#   /out/dotnet/release-r2r     Release CoreLib
# Uses the official crossgen2 of the same runtime version (microsoft.netcore.app.crossgen2.linux-x64), kept in
# /work/crossgen2. An assembly crossgen2 rejects is copied as is, and runs as IL (JIT) like before.
set -euo pipefail
version=10.0.16
art=/work/runtime/artifacts
fw=$art/bin/microsoft.netcore.app.runtime.freebsd-x64/Release/runtimes/freebsd-x64/lib/net10.0
cg_dir=/work/crossgen2
cg=$cg_dir/pkg/tools/crossgen2
jobs=$(nproc)

if [ ! -x "$cg" ]; then
    mkdir -p "$cg_dir"
    curl -sSLf -o "$cg_dir/cg.nupkg" \
        "https://api.nuget.org/v3-flatcontainer/microsoft.netcore.app.crossgen2.linux-x64/$version/microsoft.netcore.app.crossgen2.linux-x64.$version.nupkg"
    python3 -c "import sys, zipfile; zipfile.ZipFile(sys.argv[1]).extractall(sys.argv[2])" "$cg_dir/cg.nupkg" "$cg_dir/pkg"
    chmod +x "$cg"
fi

# compile <out dir> <corelib> <input dll>...: one crossgen2 per assembly, $jobs at a time.
compile() {
    local out=$1 corelib=$2
    shift 2
    mkdir -p "$out"
    printf '%s\n' "$@" | xargs -P "$jobs" -I{} bash -c '
        in={}; name=$(basename "$in"); out='"$out"'
        if ! '"$cg"' "$in" -o "$out/$name" --targetos:freebsd --targetarch:x64 -O \
                -r "'"$fw"'/*.dll" -r '"$corelib"' -r "/out/dotnet/aspnetcore/*.dll" > "$out/$name.log" 2>&1; then
            echo "  as IL: $name ($(grep -m1 -i error "$out/$name.log" || tail -1 "$out/$name.log"))"
            cp "$in" "$out/$name"
        fi
        rm -f "$out/$name.log"'
    echo "$out: $(ls "$out"/*.dll | wc -l) assemblies"
}

checked_corelib=$art/bin/coreclr/freebsd.x64.Checked/IL/System.Private.CoreLib.dll
release_corelib=$art/bin/coreclr/freebsd.x64.Release/IL/System.Private.CoreLib.dll

if [ "${1:-}" = app ]; then
    src=/out/apps/$2
    dst=/out/apps/$2-r2r
    [ -d "$src" ] || { echo "no app at $src"; exit 1; }
    rm -rf "$dst"
    (cd "$src" && find . -type d) | while read -r d; do mkdir -p "$dst/$d"; done
    (cd "$src" && find . -type f ! -name '*.dll') | while read -r f; do cp "$src/$f" "$dst/$f"; done
    # References: framework, ASP.NET Core, the app's own folder and the folder of the assembly itself (plugins
    # bring their own dependencies). Resource-only and native files fail to compile and are copied as they are.
    (cd "$src" && find . -type f -name '*.dll') | xargs -P "$jobs" -I{} bash -c '
        rel={}; in='"$src"'/$rel; out='"$dst"'/$rel
        if ! '"$cg"' "$in" -o "$out" --targetos:freebsd --targetarch:x64 -O \
                -r "'"$fw"'/*.dll" -r '"$release_corelib"' -r "/out/dotnet/aspnetcore/*.dll" \
                -r "'"$src"'/*.dll" -r "$(dirname "$in")/*.dll" > "$out.log" 2>&1; then
            cp "$in" "$out"
            echo "  as IL: $rel"
        fi
        rm -f "$out.log"'
    echo "$dst: $(find "$dst" -name '*.dll' | wc -l) assemblies"
    exit 0
fi

rm -rf /out/dotnet/shared-r2r /out/dotnet/aspnetcore-r2r /out/dotnet/release-r2r
compile /out/dotnet/shared-r2r "$checked_corelib" "$fw"/*.dll "$checked_corelib"
compile /out/dotnet/aspnetcore-r2r "$release_corelib" /out/dotnet/aspnetcore/*.dll
compile /out/dotnet/release-r2r "$release_corelib" "$release_corelib"
du -sh /out/dotnet/shared-r2r /out/dotnet/aspnetcore-r2r /out/dotnet/release-r2r
