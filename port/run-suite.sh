#!/bin/bash
# One full conformance run on the console plus a LAN load test from the PC, for one runtime flavor.
#   port/run-suite.sh [checked|release] [load_seconds=20]
# Expects: deploy.py app samples/conformance/out conformance; deploy.py conf conformance aspnetcore=1
#          env.CONFORMANCE_SERVE_SECONDS=60 (the app serves on :5000 first, then runs its checks).
# Writes out/suite-<flavor>.log (console output) and out/bench-<flavor>.txt (load test lines).
set -uo pipefail
flavor="${1:-checked}"
load_seconds="${2:-20}"
root="$(cd "$(dirname "$0")/.." && pwd -W)"  # Windows path: python/dotnet get no path conversion
host="${PS5_HOST:-10.0.0.148}"
log="$root/out/suite-$flavor.log"
bench="$root/out/bench-$flavor.txt"
loadtest="$root/tools/loadtest/bin/Release/net10.0/loadtest.dll"
export MSYS_NO_PATHCONV=1

[ -f "$loadtest" ] || dotnet build "$root/tools/loadtest" -c Release --nologo -v q
started=$(date +%s)
FLAVOR="$flavor" python "$root/port/deploy.py" run 3600 > "$log" 2>&1 &
run_pid=$!

for _ in $(seq 1 300); do
    grep -q "serve: listening" "$log" 2>/dev/null && break
    kill -0 $run_pid 2>/dev/null || break
    sleep 1
done
if grep -q "serve: listening" "$log"; then
    echo "[$flavor] serving after $(( $(date +%s) - started )) s (launch to listening, incl. upload if any)" | tee "$bench"
    for path in /plaintext /json; do
        dotnet "$loadtest" "http://$host:5000$path" "$load_seconds" 32 3 2>&1 | tee -a "$bench"
    done
else
    echo "[$flavor] serve phase not reached; see $log" | tee "$bench"
fi
wait $run_pid
echo "[$flavor] finished after $(( $(date +%s) - started )) s"
grep -aE "^=== |^  - |^\[FAIL\]|^\[TIMEOUT\]|ps5host: exit" "$log"
