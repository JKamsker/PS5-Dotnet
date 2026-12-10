#!/bin/bash
# The "linker" the NativeAOT targets call (CppCompilerAndLinker), in the container. It keeps the standard arguments
# (app object, -o, the runtime libraries, --gc-sections plus the __modules linker script), drops the FreeBSD
# package libraries the payload SDK does not have, and adds the PS5 parts:
#   - libps5aot.a: main() — config file, log redirection, crash reporter, console settings — before the runtime;
#   - the config path baked into the app (PS5AOT_CONFIG);
#   - static ICU and OpenSSL, the syscall wrappers (see hosts/ps5host/ps5syscalls.c), SceSystemService.
set -euo pipefail
cxx=/opt/ps5-wrap/ps5-clang++
lib=${PS5AOT_LIB:-/out/aot/lib}

for a in "$@"; do
    # The targets probe the lld version (above 12 they add a linker script that keeps __modules). The SDK's clang
    # always links with its own lld and rejects -fuse-ld, so answer for it.
    case "$a" in -Wl,--version) echo "LLD 18.1.8 (compatible with GNU linkers)"; exit 0 ;; esac
done

args=()
for a in "$@"; do
    case "$a" in
        -lgssapi_krb5|-linotify|-ldl|-lrt|-lm|-Wl,--version-script=*|-Wl,--export-dynamic|--target=*|-gz=zlib|-fuse-ld=*) ;;
        -L*/usr/local/lib|*/libSystem.Net.Security.Native.a) ;;
        # The SDK's clang uses its payload linker script (segments, __eh_frame_* for libunwind) only when no -T is
        # given; the targets' script just keeps __modules (OVERWRITE_SECTIONS), so pass both.
        -Wl,-T,*) args+=("-Wl,-T,$PS5_PAYLOAD_SDK/ldscripts/elf_x86_64.x" "$a") ;;
        *) args+=("$a") ;;
    esac
done

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
printf 'const char ps5aot_config_path[] = "%s";\n' "${PS5AOT_CONFIG:?PS5AOT_CONFIG not set}" > "$tmp/config.c"
/opt/ps5-wrap/ps5-clang -c -O2 "$tmp/config.c" -o "$tmp/config.o"

# Same list as ps5host (hosts/ps5host/ps5syscalls.list in the synced runtime tree).
wraps=()
while read -r s; do
    [[ "$s" =~ ^[a-z_0-9]+$ ]] && wraps+=("-Wl,--wrap=$s")
done < /work/runtime/src/coreclr/hosts/ps5host/ps5syscalls.list
[ "${#wraps[@]}" -gt 10 ] || { echo "ld.sh: syscall wrap list missing" >&2; exit 1; }

"$cxx" -pie "${args[@]}" "$tmp/config.o" \
    "$lib/libps5aot.a" \
    "$lib/libicui18n.a" "$lib/libicuuc.a" "$lib/libicudata.a" \
    "$lib/libssl.a" "$lib/libcrypto.a" \
    -lSceSystemService -lpthread "${wraps[@]}"
# No exec: the EXIT trap removes $tmp.
