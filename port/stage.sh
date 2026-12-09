#!/bin/bash
# Build ps5host and stage the deployable tree into /out (mounted from PS5-Dotnet/out):
#   /out/ps5host.elf, /out/dotnet/shared/*.dll (framework + CoreLib)
set -e
bash /src/ninja-k.sh ps5host
art=/work/runtime/artifacts
obj=$art/obj/coreclr/freebsd.x64.Checked
cp $obj/hosts/ps5host/ps5host /out/ps5host.elf
mkdir -p /out/dotnet/shared
rsync -a --delete $art/bin/microsoft.netcore.app.runtime.freebsd-x64/Release/runtimes/freebsd-x64/lib/net10.0/ /out/dotnet/shared/
cp $art/bin/coreclr/freebsd.x64.Checked/IL/System.Private.CoreLib.dll /out/dotnet/shared/
ls -la /out/ps5host.elf; ls /out/dotnet/shared | wc -l
