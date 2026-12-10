#!/bin/bash
# Soak test: samples/web on the console under steady LAN load for N minutes, sampling /info once a minute.
#   port/soak.sh [checked|release] [minutes=30]       R2R=0 runs the IL framework instead of the ReadyToRun one
# Expects: deploy.py app samples/web/out web (and deploy.py r2r unless R2R=0). Writes the web conf itself, so put the
# conformance conf back afterwards. Needs a console turned on by hand: one woken over the network rests after ~5 min.
# Writes out/soak-<flavor>.log (console output) and out/soak-<flavor>.txt (one load line + one /info line per minute).
set -uo pipefail
flavor="${1:-release}"
minutes="${2:-30}"
root="$(cd "$(dirname "$0")/.." && pwd -W)"
host="${PS5_HOST:-10.0.0.148}"
log="$root/out/soak-$flavor.log"
report="$root/out/soak-$flavor.txt"
loadtest="$root/tools/loadtest/bin/Release/net10.0/loadtest.dll"
export MSYS_NO_PATHCONV=1

[ -f "$loadtest" ] || dotnet build "$root/tools/loadtest" -c Release --nologo -v q
r2r_arg=$([ "${R2R:-1}" = 1 ] && echo r2r=1)
python "$root/port/deploy.py" conf web aspnetcore=1 $r2r_arg "env.RUN_SECONDS=$(( minutes * 60 + 120 ))" > /dev/null
started=$(date +%s)
FLAVOR="$flavor" python "$root/port/deploy.py" run $(( minutes * 60 + 300 )) > "$log" 2>&1 &
run_pid=$!

for _ in $(seq 1 120); do
    curl -sf -m 2 "http://$host:5000/info" > /dev/null && break
    kill -0 $run_pid 2>/dev/null || break
    sleep 1
done
echo "[$flavor] soak: serving after $(( $(date +%s) - started )) s, $minutes min of load" | tee "$report"

misses=0
for minute in $(seq 1 "$minutes"); do
    load=$(dotnet "$loadtest" "http://$host:5000/" 45 16 1 2>&1 | tail -1)
    cpu=$(dotnet "$loadtest" "http://$host:5000/fib/24" 8 4 0 2>&1 | tail -1)
    info=$(curl -sf -m 5 "http://$host:5000/info")
    if [ -z "$info" ]; then
        misses=$((misses + 1))
        echo "min $minute: /info did not answer ($misses)" | tee -a "$report"
        [ $misses -ge 2 ] && break
        continue
    fi
    misses=0
    echo "min $minute: $load | ${cpu%% (*} | $info" | tee -a "$report"
done

wait $run_pid
echo "[$flavor] soak finished after $(( $(date +%s) - started )) s" | tee -a "$report"
grep -aE "ps5host: (exit|fatal)|Unhandled" "$log" | tee -a "$report"
echo "exec-page EPERM retries: $(grep -ac 'refused (EPERM)' "$log")" | tee -a "$report"
