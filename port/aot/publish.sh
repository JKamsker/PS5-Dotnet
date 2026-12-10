#!/bin/bash
# NativeAOT publish for the PS5, in the container (port/dock.sh aot/publish.sh <name>; normally via
# port/publish-aot.sh). Compiles /out/aot-src/<name> with ILC for freebsd-x64 against the PS5 runtime in /out/aot
# (port/dock.sh build-aot.sh) and links one payload ELF: /out/apps/<name>-aot/<name>.elf (stripped), plus the app's
# content files. The unstripped ELF, for llvm-symbolizer on crash reports, goes to /out/apps/<name>-aot-symbols/.
set -euo pipefail
name=$1
src=/out/aot-src/$name
out=/out/apps/$name-aot
version=10.0.16
proj=$(ls "$src"/*.csproj | head -1)
[ -f /out/aot/lib/libps5aot.a ] || { echo "run port/dock.sh build-aot.sh first" >&2; exit 1; }

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export PS5AOT_CONFIG=${PS5AOT_CONFIG:-/data/dotnet/aot/$name/$name.conf}
dotnet=/work/runtime/.dotnet/dotnet

# The linker the targets call must be an executable path; /src is mounted from Windows without exec bits.
install -m 755 /src/aot/ld.sh /tmp/ps5aot-ld

rm -rf "$out" "$src/bin" "$src/obj"
"$dotnet" publish "$proj" -c Release -r linux-x64 -o "$out" \
    -p:PublishAot=true -p:_targetOS=freebsd \
    -p:IlcToolsPath=/work/ilc/$version/tools/ \
    -p:IlcSdkPath=/out/aot/lib/ -p:IlcFrameworkPath=/out/aot/framework/ -p:IlcFrameworkNativePath=/out/aot/lib/ \
    -p:CppCompilerAndLinker=/tmp/ps5aot-ld -p:StripSymbols=false \
    -p:CustomAfterMicrosoftCommonTargets=/src/aot/ps5aot.targets -p:IlcDehydrate=false \
    "${@:2}"

# The publish names the binary after the project; the payload is <name>.elf.
bin="$out/$(basename "$proj" .csproj)"
symbols=/out/apps/$name-aot-symbols
rm -rf "$symbols" && mkdir -p "$symbols"
mv "$bin" "$symbols/$name.elf"
llvm-strip -o "$out/$name.elf" "$symbols/$name.elf"
rm -f "$out"/*.dbg "$out"/*.pdb
ls -la "$out" | head -20
