#!/bin/bash
# Shows that an app is updated on the console by replacing only its managed files: the host ELF, the runtime and
# the framework stay as they are. Builds samples/web twice (InformationalVersion app-v1, then app-v2), uploads only
# the app folder each time, runs it and prints GET /version (build label + module version id).
#   port/app-swap-demo.sh [checked|release]
# Writes out/app-swap-<n>.log (console output) per run.
set -uo pipefail
export FLAVOR="${1:-release}"
root="$(cd "$(dirname "$0")/.." && pwd -W)"  # Windows path: python/dotnet get no path conversion
host="${PS5_HOST:-10.0.0.148}"
run_seconds=25
export MSYS_NO_PATHCONV=1

swap() {
    local label="$1" n="$2"
    local log="$root/out/app-swap-$n.log"
    rm -rf "$root/samples/web/out"
    dotnet publish "$root/samples/web" -c Release -o "$root/samples/web/out" \
        -p:InformationalVersion="$label" -p:IncludeSourceRevisionInInformationalVersion=false -nologo -v q \
        || { echo "build $label failed"; return 1; }
    echo "[$label] upload (app files only):"
    python "$root/port/deploy.py" app "$root/samples/web/out" web 2>&1 | grep -E "uploaded"
    python "$root/port/deploy.py" run $((run_seconds + 15)) > "$log" 2>&1 &
    local run_pid=$!
    for _ in $(seq 1 60); do
        grep -aq "Now listening\|Application started" "$log" 2>/dev/null && break
        sleep 1
    done
    echo "[$label] GET /version: $(curl -s -m 5 "http://$host:5000/version")"
    wait $run_pid
}

python "$root/port/deploy.py" conf web aspnetcore=1 env.RUN_SECONDS=$run_seconds | tail -1
swap app-v1 1 && swap app-v2 2
