#!/bin/bash
# Build netcoredbg (Samsung's MIT-licensed .NET debugger, speaks DAP and MI) with the PS5 patch: attach over the TCP
# debugger transport with the PS5-target mscordbi/DAC from build-dbi.sh, and map module paths to local folders.
# (Makefiles, not Ninja: its CMake lists a "*.cs" wildcard dependency that only Make tolerates.)
# Usage (inside the ps5-dotnet-port container): port/dock.sh debugger/build-netcoredbg.sh   -> /out/debugger/netcoredbg/
# Needs network access from the container (git clone, .NET SDK download) on the first run.
set -euo pipefail
NCDB_COMMIT=9744e1f  # netcoredbg 3.2.0-1
work=/work/netcoredbg
sdk=/work/dotnet-sdk
if [ ! -x $sdk/dotnet ]; then
    curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
    bash /tmp/dotnet-install.sh --channel 10.0 --install-dir $sdk
fi
if [ ! -d $work/.git ]; then
    git clone -q https://github.com/Samsung/netcoredbg.git $work
fi
cd $work
git fetch -q --depth 1 origin "$NCDB_COMMIT" 2>/dev/null || true
git checkout -q -f "$NCDB_COMMIT"
git apply /src/debugger/netcoredbg-ps5.patch
rm -rf build && mkdir -p build && cd build
cmake .. -DCMAKE_BUILD_TYPE=Release -DCMAKE_C_COMPILER=clang -DCMAKE_CXX_COMPILER=clang++ \
    -DCORECLR_DIR=/work/runtime/src/coreclr -DDOTNET_DIR=$sdk -DCMAKE_INSTALL_PREFIX=/work/netcoredbg-out
make -j"$(nproc)" install
rm -rf /out/debugger/netcoredbg && mkdir -p /out/debugger && cp -r /work/netcoredbg-out /out/debugger/netcoredbg
ls /out/debugger/netcoredbg | head -20
