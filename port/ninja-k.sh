#!/bin/bash
# Re-sync sources and run ninja with keep-going in the configured CoreCLR obj dir; print unique errors.
sh /src/sync.sh
export CLR_PS5=1 ROOTFS_DIR="$PS5_PAYLOAD_SDK/target" TARGET_BUILD_ARCH=x64
cd /work/runtime/artifacts/obj/coreclr/freebsd.x64.${FLAVOR:-Checked}
ninja -k 0 "$@" > /work/ninja.log 2>&1; rc=$?
grep -E "error:|undefined symbol" /work/ninja.log | sed -E "s#/work/runtime/##" | sort | uniq -c | sort -rn | head -${TOPN:-0} >/dev/null
echo "rc=$rc failed=$(grep -c '^FAILED' /work/ninja.log)"
echo "--- first error per failed file ---"
grep -E "error:" /work/ninja.log | sed -E 's#/work/runtime/##' | awk -F: '!seen[$1]++' | head -${TOPF:-80}
