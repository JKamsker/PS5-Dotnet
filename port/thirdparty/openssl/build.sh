#!/bin/bash
# Cross-compile OpenSSL (static libcrypto.a + libssl.a, PIC) for the PS5 payload target.
# Runs inside the ps5-dotnet-port container:
#   MSYS_NO_PATHCONV=1 docker run --rm -v "<repo>/port:/src:ro" -v ps5-dotnet-work:/work \
#     ps5-dotnet-port bash /src/thirdparty/openssl/build.sh
# Uses only /work/thirdparty/openssl (dl/ = tarball cache, build/ = scratch, install/ = output).
set -euo pipefail

OPENSSL_VERSION="3.5.10"
OPENSSL_SHA256="809c73022dfbda5dc7c6c6908cb838d59cbbace61c02f4e6b5cbf0b3c456ca03"
OPENSSL_URL="https://github.com/openssl/openssl/releases/download/openssl-${OPENSSL_VERSION}/openssl-${OPENSSL_VERSION}.tar.gz"
OPENSSL_DIR_ON_CONSOLE="/data/dotnet/ssl"   # OPENSSLDIR baked into libcrypto (openssl.cnf, certs/)

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="/work/thirdparty/openssl"
DL="$ROOT/dl"
BUILD="$ROOT/build"
PREFIX="$ROOT/install"
TARBALL="$DL/openssl-${OPENSSL_VERSION}.tar.gz"

: "${PS5_PAYLOAD_SDK:?PS5_PAYLOAD_SDK not set}"
SDKBIN="$PS5_PAYLOAD_SDK/bin"
export CC=/opt/ps5-wrap/ps5-clang
export CXX=/opt/ps5-wrap/ps5-clang++
export AR="$SDKBIN/prospero-ar"
export RANLIB="$SDKBIN/prospero-ranlib"
export NM="$SDKBIN/prospero-nm"

start=$(date +%s)
mkdir -p "$DL"

# --- download (cached) + verify ---------------------------------------------------------
if ! echo "$OPENSSL_SHA256  $TARBALL" | sha256sum -c --status 2>/dev/null; then
  echo "==> downloading $OPENSSL_URL"
  curl -fL --retry 3 -o "$TARBALL.part" "$OPENSSL_URL"
  mv "$TARBALL.part" "$TARBALL"
fi
echo "$OPENSSL_SHA256  $TARBALL" | sha256sum -c -

# --- clean extract -----------------------------------------------------------------------
rm -rf "$BUILD" "$PREFIX"
mkdir -p "$BUILD"
tar xzf "$TARBALL" -C "$BUILD"
SRC="$BUILD/openssl-${OPENSSL_VERSION}"
cd "$SRC"

# --- configure ---------------------------------------------------------------------------
# BSD-x86_64: closest stock target (FreeBSD libc, ELF, x86_64 perlasm "elf" flavour).
# no-shared/no-dso/no-module: static only, no dlopen; providers (incl. legacy) built in.
# no-async: no makecontext/swapcontext fibers (ucontext layout on PS5 is non-standard).
# --with-rand-seed=devrandom: seed only from /dev/urandom (no getrandom(), KERN_ARND untested).
CONFIG_ARGS=(
  BSD-x86_64
  --prefix="$PREFIX"
  --libdir=lib
  --openssldir="$OPENSSL_DIR_ON_CONSOLE"
  --with-rand-seed=devrandom
  no-shared no-dso no-module
  no-async
  no-afalgeng no-devcryptoeng no-padlockeng no-capieng no-ktls
  no-tests no-apps no-docs no-demos no-fuzz-afl no-fuzz-libfuzzer
  -fPIC
)
echo "==> ./Configure ${CONFIG_ARGS[*]}"
./Configure "${CONFIG_ARGS[@]}"

# --- build + install (libs and headers only) ---------------------------------------------
make -j"$(nproc)" build_libs
make install_dev >/dev/null

# --- link test ---------------------------------------------------------------------------
echo "==> link test"
"$CC" -O2 -I"$PREFIX/include" "$HERE/linktest.c" \
  -L"$PREFIX/lib" -lssl -lcrypto -lpthread -o "$ROOT/linktest.elf"
file "$ROOT/linktest.elf" 2>/dev/null || true

end=$(date +%s)
echo "==> done in $((end - start))s"
ls -l "$PREFIX/lib"/*.a "$ROOT/linktest.elf"
