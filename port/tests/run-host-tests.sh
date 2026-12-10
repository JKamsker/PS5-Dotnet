#!/bin/bash
# Builds and runs port/tests/hosttests.cpp natively (Linux clang in the build container) against the ps5host sources.
# Usage: port/dock.sh tests/run-host-tests.sh   (or directly in any Linux shell with clang++ and the runtime clone)
set -e
here="$(cd "$(dirname "$0")" && pwd)"
host="${PS5HOST_SRC:-$here/../runtime/src/coreclr/hosts/ps5host}"
out="$(mktemp -d)"
clang++ -std=c++17 -Wall -Wextra -Werror -D_GLIBCXX_ASSERTIONS -g -I"$host" \
    "$here/hosttests.cpp" "$host/componentdeps.cpp" "$host/runtimeconfig.cpp" -o "$out/hosttests"
"$out/hosttests"
