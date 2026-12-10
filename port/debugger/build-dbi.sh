#!/bin/bash
# Build the debugger side for PS5 targets: mscordbi + DAC (libmscordaccore) as Linux x64 libraries that understand
# the PS5 runtime's data structures. They run on the PC (this container or WSL2), inside netcoredbg, and reach the
# console over the TCP debugger transport (DOTNET_DbgTransportConnect, see debug/inc/twowaypipe.h).
# Usage (inside the ps5-dotnet-port container): port/dock.sh debugger/build-dbi.sh   -> /out/debugger/<flavor>/
#   FLAVOR=Checked (default) or Release: must match the console's runtime (stage.sh's FLAVOR; the host's log says
#   "flavor=..."), since a Checked runtime's data structures have extra fields.
set -e
flavor="${FLAVOR:-Checked}"
case "$flavor" in
    Checked) flag=-checked ;;
    Release) flag=-release ;;
    *) echo "FLAVOR must be Checked or Release" >&2; exit 2 ;;
esac
sh /src/sync.sh
cd /work/runtime
# Same data layout as the console build: FreeBSD target with the PS5 defines (CLR_PS5_DEBUG_TARGET, see
# src/coreclr/CMakeLists.txt), compiled by the container's own clang for a Linux host.
./src/coreclr/build-runtime.sh -x64 $flag -os freebsd -hostarch x64 -hostos linux -subdir ps5-dbi \
    -component debug -ninja -cmakeargs "-DCLR_CROSS_COMPONENTS_BUILD=1" -cmakeargs "-DFEATURE_EVENTSOURCE_XPLAT=0" -cmakeargs "-DCLR_PS5_DEBUG_TARGET=1" "$@"
# The libraries and their debug info (.dbg, found by gdb through the libraries' debug links), from the same build.
bin=artifacts/bin/coreclr/freebsd.x64.$flavor/ps5-dbi
out=/out/debugger/$(echo "$flavor" | tr A-Z a-z)
mkdir -p "$out"
for lib in libmscordbi.so libmscordaccore.so; do
    cp "$bin/$lib" "$bin/$lib.dbg" "$out/"
done
ls -la "$out"
