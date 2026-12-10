#!/bin/bash
# Build CoreCLR native parts for the PS5 (FreeBSD-flavoured cross build with the ps5-payload-sdk compiler).
# Usage (inside ps5-dotnet-port container): build-clr.sh [extra build-runtime.sh args]
# FLAVOR=Checked (default) or Release; each flavor has its own obj dir, so both can be built side by side.
set -e
sh /src/sync.sh
cd /work/runtime
export CLR_PS5=1 ROOTFS_DIR="$PS5_PAYLOAD_SDK/target" TARGET_BUILD_ARCH=x64
flavor="${FLAVOR:-Checked}"
exec ./src/coreclr/build-runtime.sh -x64 "-${flavor,,}" -cross -os freebsd -ninja "$@"
