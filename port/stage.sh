#!/bin/bash
# Build ps5host and stage the deployable tree into /out (mounted from PS5-Dotnet/out):
#   FLAVOR=Checked (default): /out/ps5host.elf, /out/dotnet/shared/*.dll (framework + Checked CoreLib)
#   FLAVOR=Release:           /out/ps5host-release.elf, /out/dotnet/release/System.Private.CoreLib.dll
#     (run it with framework=/data/dotnet/release:/data/dotnet/shared: the first folder's CoreLib wins)
set -e
bash /src/ninja-k.sh ps5host
art=/work/runtime/artifacts
flavor="${FLAVOR:-Checked}"
obj=$art/obj/coreclr/freebsd.x64.$flavor
corelib=$art/bin/coreclr/freebsd.x64.$flavor/IL/System.Private.CoreLib.dll
if [ "$flavor" = Checked ]; then
    cp $obj/hosts/ps5host/ps5host /out/ps5host.elf
    mkdir -p /out/dotnet/shared
    rsync -a --delete $art/bin/microsoft.netcore.app.runtime.freebsd-x64/Release/runtimes/freebsd-x64/lib/net10.0/ /out/dotnet/shared/
    cp $corelib /out/dotnet/shared/
    ls -la /out/ps5host.elf; ls /out/dotnet/shared | wc -l
else
    elf=/out/ps5host-${flavor,,}.elf
    cp $obj/hosts/ps5host/ps5host $elf
    mkdir -p /out/dotnet/${flavor,,}
    cp $corelib /out/dotnet/${flavor,,}/
    ls -la $elf /out/dotnet/${flavor,,}/
fi
