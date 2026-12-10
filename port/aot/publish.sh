#!/bin/bash
# NativeAOT publish for the PS5, in the container (port/dock.sh aot/publish.sh <name> <project folder>; normally via
# port/publish-aot.sh). Compiles /out/aot-src/<name> with ILC for freebsd-x64 against the PS5 runtime in /out/aot
# (port/dock.sh build-aot.sh) and links one payload ELF: /out/apps/<name>-aot/<name>.elf (stripped), plus the app's
# content files. The unstripped ELF, for llvm-symbolizer on crash reports, goes to /out/apps/<name>-aot-symbols/.
set -euo pipefail
name=$1
# publish-aot.sh copies the project's parent folder; $2 is the project's folder in it.
root=/out/aot-src/$name
src=$root/$2
out=/out/apps/$name-aot
version=10.0.16
proj=$(ls "$src"/*.csproj | head -1)
[ -f /out/aot/lib/libps5aot.a ] || { echo "run port/dock.sh build-aot.sh first" >&2; exit 1; }

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export PS5AOT_CONFIG=${PS5AOT_CONFIG:-/data/dotnet/aot/$name/$name.conf}
dotnet=/work/runtime/.dotnet/dotnet

# The linker the targets call must be an executable path; /src is mounted from Windows without exec bits.
install -m 755 /src/aot/ld.sh /tmp/ps5aot-ld

find "$root" -type d \( -name bin -o -name obj \) -prune -exec rm -rf {} +
rm -rf "$out"
"$dotnet" publish "$proj" -c Release -r linux-x64 -o "$out" \
    -p:PublishAot=true -p:_targetOS=freebsd \
    -p:IlcToolsPath=/work/ilc/$version/tools/ \
    -p:IlcSdkPath=/out/aot/lib/ -p:IlcFrameworkPath=/out/aot/framework/ -p:IlcFrameworkNativePath=/out/aot/lib/ \
    -p:CppCompilerAndLinker=/tmp/ps5aot-ld -p:StripSymbols=false \
    -p:CustomAfterMicrosoftCommonTargets=/src/aot/ps5aot.targets -p:IlcDehydrate=false \
    "${@:3}"

# The publish names the binary after the assembly (the project name unless AssemblyName says otherwise); the
# payload is <name>.elf. Find it as the one ELF executable in the output.
mapfile -t bins < <(find "$out" -maxdepth 1 -type f -perm -u+x ! -name '*.dbg' -exec sh -c 'head -c4 "$1" | grep -q ELF' _ {} \; -print)
[ "${#bins[@]}" -eq 1 ] || { echo "expected one native binary in $out, found: ${bins[*]:-none}" >&2; exit 1; }
bin=${bins[0]}
symbols=/out/apps/$name-aot-symbols
rm -rf "$symbols" && mkdir -p "$symbols"
mv "$bin" "$symbols/$name.elf"
llvm-strip -o "$out/$name.elf" "$symbols/$name.elf"
rm -f "$out"/*.dbg "$out"/*.pdb
ls -la "$out" | head -20
