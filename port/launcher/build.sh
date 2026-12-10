#!/bin/bash
# Builds the app launcher payload in the container: port/dock.sh launcher/build.sh -> out/launcher.elf
set -euo pipefail
/opt/ps5-wrap/ps5-clang -std=c11 -O2 -Wall -Wextra -o /out/launcher.elf /src/launcher/launcher.c
ls -la /out/launcher.elf
