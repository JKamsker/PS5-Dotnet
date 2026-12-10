#!/bin/bash
# Debug adapter for a .NET app on the PS5: netcoredbg speaking DAP on stdin/stdout, attached over the runtime's TCP
# debugger transport. Started by port/ide.py adapter (from VS Code, VS 2022 or Rider), inside the ps5-dotnet-port
# container with the build volume at /work, out/ at /out (read-only), the app's local publish folder at /app and
# out/debugger-logs at /logs (writable).
#   ps5dbg.sh <console>:<port> <app folder on the console> [netcoredbg args]
set -euo pipefail
export DOTNET_DbgTransportConnect="$1"
# PS5-target DBI + DAC (build-dbi.sh), for the console runtime's flavor (PS5_FLAVOR: checked, the default, or release)
export NCDB_REMOTE_DBI="/out/debugger/${PS5_FLAVOR:-checked}/libmscordbi.so"
export NCDB_REMOTE_PATH_MAP="$2=/app"                              # symbols: the console's app folder -> /app
host_clr=$(ls -d /work/dotnet-sdk/shared/Microsoft.NETCore.App/10.*/ | sort -V | tail -1)
export NCDB_REMOTE_HOST_CORECLR="${host_clr}libcoreclr.so"         # runs netcoredbg's own managed part
# stdout carries the protocol: everything else goes to stderr.
if [ -n "${NCDB_GDB:-}" ]; then  # diagnosis: run under gdb (install it first), output to /logs/gdb.txt;
                                 # NCDB_GDB_SCRIPT: a gdb script to run first (breakpoints)
    exec gdb -q -batch -ex "set pagination off" -ex "set logging file /logs/gdb.txt" -ex "set logging redirect on" \
        -ex "set logging enabled on" -ex "handle SIGUSR1 SIGUSR2 SIG34 SIG35 nostop noprint" \
        ${NCDB_GDB_SCRIPT:+-x "$NCDB_GDB_SCRIPT"} -ex run -ex "thread apply all bt 25" \
        --args /out/debugger/netcoredbg/netcoredbg --interpreter=vscode "${@:3}"
fi
exec /out/debugger/netcoredbg/netcoredbg --interpreter=vscode "${@:3}"
