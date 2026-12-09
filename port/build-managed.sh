#!/bin/bash
# Build System.Private.CoreLib (Checked, to match the runtime) and the managed shared framework for freebsd-x64.
set -e
sh /src/sync.sh
cd /work/runtime
exec ./build.sh -subset clr.corelib+libs.sfx -os freebsd -arch x64 -rc Checked -lc Release /p:CrossBuild=false "$@"
