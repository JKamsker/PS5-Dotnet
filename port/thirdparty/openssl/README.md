# OpenSSL for the PS5 payload target

Static, position-independent `libcrypto.a` + `libssl.a` for linking
`System.Security.Cryptography.Native` into the PIE payload ELF.

- **Version:** OpenSSL 3.5.10 (3.5 LTS), from
  `https://github.com/openssl/openssl/releases/download/openssl-3.5.10/openssl-3.5.10.tar.gz`
- **SHA-256:** `809c73022dfbda5dc7c6c6908cb838d59cbbace61c02f4e6b5cbf0b3c456ca03`
  (matches both the GitHub release `.sha256` and openssl.org; pinned in `build.sh`)

## Build

```sh
MSYS_NO_PATHCONV=1 docker run --rm \
  -v "C:/Users/Jonas/repos/private/JKamsker/PS5-Dotnet/port:/src:ro" \
  -v ps5-dotnet-work:/work ps5-dotnet-port bash /src/thirdparty/openssl/build.sh
```

Each run is a clean build (~20 s on 32 cores; the tarball is cached in `dl/`).
It only touches `/work/thirdparty/openssl/`.

## Outputs (in the `ps5-dotnet-work` volume)

| Path | Contents |
|------|----------|
| `/work/thirdparty/openssl/install/include/openssl/` | headers |
| `/work/thirdparty/openssl/install/lib/libcrypto.a`, `libssl.a` | static libs (PIC, asm enabled) |
| `/work/thirdparty/openssl/install/lib/{pkgconfig,cmake}/` | pkg-config / CMake package files |
| `/work/thirdparty/openssl/linktest.elf` | link test (`linktest.c`), PIE, not run at build time |

Link with `-lssl -lcrypto -lpthread`.

## Configure

```
./Configure BSD-x86_64 --prefix=/work/thirdparty/openssl/install --libdir=lib \
  --openssldir=/data/dotnet/ssl --with-rand-seed=devrandom \
  no-shared no-dso no-module no-async \
  no-afalgeng no-devcryptoeng no-padlockeng no-capieng no-ktls \
  no-tests no-apps no-docs no-demos no-fuzz-afl no-fuzz-libfuzzer -fPIC
```

CC/AR/RANLIB/NM are `/opt/ps5-wrap/ps5-clang` and the SDK's `prospero-ar`/`-ranlib`/`-nm`.

- `BSD-x86_64`: closest stock target (FreeBSD libc, ELF, x86_64 perlasm). Assembly is
  **enabled** (AES-NI, VPAES/BSAES, GHASH, SHA1/256/512, ChaCha/Poly1305, x25519, P-256, BN Montgomery).
- `no-shared no-dso no-module`: static only, no `dlopen`. Providers (default, base, and
  legacy via `STATIC_LEGACY`) are built into libcrypto. Engines API is kept (headers/
  functions exist for .NET's shim) but dynamic engines are impossible.
- `no-async`: avoids `makecontext`/`swapcontext` fibers (PS5 ucontext layout is non-standard;
  .NET does not use ASYNC jobs). The ASYNC API still exists as the null implementation.
- `--with-rand-seed=devrandom`: seed only from `/dev/urandom` (no `getrandom()`, `KERN_ARND` untested).
- `--openssldir=/data/dotnet/ssl`: on-console location of `openssl.cnf` and `certs/`
  (override at runtime with `OPENSSL_CONF` / `SSL_CERT_FILE` / `SSL_CERT_DIR`).
- Engine accelerators for other OSes and everything not needed for the libs are disabled.

## Notes

- Nothing had to be stubbed; the link test links cleanly. All remaining imports resolve
  against `libkernel_web`, `libSceLibcInternal`, `libSceNet` (no TEXTREL, no `dlopen`,
  `makecontext`, `getrandom`, `sysctl` references in the libs).
- `ENGINESDIR`/`MODULESDIR` strings baked into libcrypto point at the `/work/...` install
  prefix; they are unused because dynamic loading is disabled.
- One harmless warning: unused `sysctl_random` in `rand_unix.c` (devrandom-only seeding).
