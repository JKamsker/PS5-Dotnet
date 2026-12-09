#!/bin/bash
# Build ICU as static, position-independent libraries for the PS5 (ps5-payload-sdk), data as a separate archive.
# Runs inside the ps5-dotnet-port container; touches only /work/thirdparty/icu:
#   MSYS_NO_PATHCONV=1 docker run --rm -v "<repo>/port:/src:ro" -v ps5-dotnet-work:/work ps5-dotnet-port \
#       bash /src/thirdparty/icu/build.sh            # clean build: host tools, PS5 libs + data, link test
#   ... bash /src/thirdparty/icu/build.sh linktest   # only rebuild linktest.elf against the installed libs
# Output: /work/thirdparty/icu/install/{include,lib/libicu{uc,i18n,data}.a,share/icu/77.1/icudt77l.dat}
#         /work/thirdparty/icu/linktest.elf (link proof only; never run it here)
set -euo pipefail

ICU_VERSION=77.1
ICU_TGZ=icu4c-77_1-src.tgz
ICU_URL=https://github.com/unicode-org/icu/releases/download/release-77-1/$ICU_TGZ
# From SHASUM512.txt of the release (the release's sources.md5 agrees: bc0132b4c43db8455d2446c3bae58898).
ICU_SHA512=a47d6d9c327d037a05ea43d1d1a06b2fd757cc02a94f7c1a238f35cfc3dfd4ab78d0612790f3a3cca0292c77412a9c2c15c8f24b718f79a857e007e66f07e7cd

ROOT=/work/thirdparty/icu
SCRIPT_DIR=$(cd "$(dirname "$0")" && pwd)
SDK=${PS5_PAYLOAD_SDK:?PS5_PAYLOAD_SDK not set (run inside the ps5-dotnet-port container)}
JOBS=${JOBS:-$(nproc)}
PREFIX=$ROOT/install

# Options shared by the host and the PS5 build: libraries only, nothing .NET does not use.
COMMON_OPTS=(--enable-static --disable-shared --disable-tests --disable-samples --disable-extras
             --disable-icuio --disable-layoutex --with-data-packaging=archive)

log() { echo "=== [icu $(date +%T)] $*"; }

# Run a command with its output in a log file in the current directory; show the log's tail if it fails.
logged() {
    local file=$1; shift
    "$@" > "$file" 2>&1 || { tail -n 60 "$file"; echo "failed: $* (log: $PWD/$file)" >&2; exit 1; }
}

fetch_source() {
    mkdir -p "$ROOT/dl"
    if [ ! -f "$ROOT/dl/$ICU_TGZ" ]; then
        log "downloading $ICU_URL"
        curl -fsSL -o "$ROOT/dl/$ICU_TGZ.part" "$ICU_URL"
        mv "$ROOT/dl/$ICU_TGZ.part" "$ROOT/dl/$ICU_TGZ"
    fi
    echo "$ICU_SHA512  $ROOT/dl/$ICU_TGZ" | sha512sum -c - || {
        echo "checksum mismatch: delete $ROOT/dl/$ICU_TGZ and retry" >&2; exit 1; }
    rm -rf "$ROOT/src" && mkdir -p "$ROOT/src"
    tar xzf "$ROOT/dl/$ICU_TGZ" -C "$ROOT/src"
    configure_headers
}

# Bake the build configuration into uconfig.h (ICU's recommended place; platform.h includes it first), so the
# installed headers carry it and consumers need no extra -D flags:
# - U_STATIC_IMPLEMENTATION: without it U_EXPORT/U_IMPORT become __declspec(dllexport/dllimport), because the
#   PS-family clang accepts declspec.
# - U_DISABLE_RENAMING: System.Globalization.Native's STATIC_ICU shim defines it itself (unless LOCAL_BUILD), so the
#   library must export unversioned names (ucol_open, not ucol_open_77).
# - U_CHARSET_IS_UTF8: the console has no locale database; take UTF-8 as the default charset instead of asking
#   nl_langinfo, which also keeps converters out of char* paths.
# - U_SIZEOF_WCHAR_T from the compiler: platform.h guesses 4 for anything it does not know, but PS-family wchar_t
#   is 2 bytes (UTF-16). U_WCHAR_IS_UTF16 is set explicitly because umachine.h only infers it from
#   __STDC_ISO_10646__, which the SDK's FreeBSD headers do not define; it makes u_strToWCS/u_strFromWCS plain
#   UTF-16 copies instead of conversions through the C library's mbstowcs/wcstombs.
configure_headers() {
    local h="$ROOT/src/icu/source/common/unicode/uconfig.h"
    sed -i '/^#define __UCONFIG_H__/r /dev/stdin' "$h" <<'EOF'

/* PS5 build (port/thirdparty/icu/build.sh): static libraries, unversioned symbols, UTF-8 default charset. */
#ifndef U_STATIC_IMPLEMENTATION
#define U_STATIC_IMPLEMENTATION 1
#endif
#ifndef U_DISABLE_RENAMING
#define U_DISABLE_RENAMING 1
#endif
#ifndef U_CHARSET_IS_UTF8
#define U_CHARSET_IS_UTF8 1
#endif
#if !defined(U_SIZEOF_WCHAR_T) && defined(__SIZEOF_WCHAR_T__)
#define U_SIZEOF_WCHAR_T __SIZEOF_WCHAR_T__
#endif
#if defined(__SCE__) && U_SIZEOF_WCHAR_T == 2 && !defined(U_WCHAR_IS_UTF16) && !defined(U_WCHAR_IS_UTF32)
#define U_WCHAR_IS_UTF16
#endif
EOF
    grep -q 'PS5 build' "$h" || { echo "failed to patch $h" >&2; exit 1; }
}

# Native (Linux) build: cross builds run its tools (genrb, pkgdata, icupkg, ...) to produce the data.
build_host() {
    log "host build"
    rm -rf "$ROOT/build-host" && mkdir -p "$ROOT/build-host" && cd "$ROOT/build-host"
    CC=clang CXX=clang++ CFLAGS=-O2 CXXFLAGS=-O2 \
        logged configure.log "$ROOT/src/icu/source/configure" "${COMMON_OPTS[@]}"
    logged make.log make -j"$JOBS"
}

build_ps5() {
    log "PS5 cross build"
    rm -rf "$ROOT/build-ps5" "$PREFIX" && mkdir -p "$ROOT/build-ps5" && cd "$ROOT/build-ps5"
    # The SDK driver supplies -target x86_64-sie-ps5; the --host triple only selects ICU's FreeBSD settings
    # (config.sub does not know sie-ps5). --disable-renaming matches the uconfig.h define (icu.pc DEFS).
    CC=/opt/ps5-wrap/ps5-clang CXX=/opt/ps5-wrap/ps5-clang++ \
    AR="$SDK/bin/prospero-ar" RANLIB="$SDK/bin/prospero-ranlib" \
    CFLAGS="-fPIC -O2" CXXFLAGS="-fPIC -O2" \
        logged configure.log "$ROOT/src/icu/source/configure" \
            --build=x86_64-pc-linux-gnu --host=x86_64-unknown-freebsd11.4 \
            --with-cross-build="$ROOT/build-host" --prefix="$PREFIX" \
            "${COMMON_OPTS[@]}" --disable-tools --disable-dyload --disable-renaming
    logged make.log make -j"$JOBS"
    logged install.log make install
}

build_linktest() {
    log "link test"
    cd "$ROOT"
    # No ICU -D flags: the installed headers carry the configuration. The clang++ driver adds -lc++ -lc++abi
    # -lunwind itself (a link through the C driver needs them explicitly); pthreads come from libkernel_web.
    /opt/ps5-wrap/ps5-clang++ -fPIC -O2 -I"$PREFIX/include" \
        -o "$ROOT/linktest.elf" "$SCRIPT_DIR/linktest.cpp" \
        -L"$PREFIX/lib" -licui18n -licuuc -licudata
    file "$ROOT/linktest.elf"
}

report() {
    log "outputs"
    ls -l "$PREFIX/lib"/*.a "$PREFIX/share/icu/$ICU_VERSION"/*.dat "$ROOT/linktest.elf"
}

case "${1:-all}" in
    all)
        start=$SECONDS
        fetch_source
        build_host
        build_ps5
        build_linktest
        report
        log "clean build took $((SECONDS - start)) s"
        ;;
    linktest) build_linktest; report ;;
    *) echo "usage: build.sh [all|linktest]" >&2; exit 2 ;;
esac
