# ICU for the PS5

Static ICU libraries for linking `System.Globalization.Native` (STATIC_ICU) into the payload, with the data as a
separate file. Build (about 70 s from scratch on 32 cores), touching only `/work/thirdparty/icu` in the volume:

```sh
MSYS_NO_PATHCONV=1 docker run --rm -v "C:/Users/Jonas/repos/private/JKamsker/PS5-Dotnet/port:/src:ro" \
    -v ps5-dotnet-work:/work ps5-dotnet-port bash /src/thirdparty/icu/build.sh   # add "linktest" to relink only
```

## Source

ICU **77.1**, `icu4c-77_1-src.tgz` from the `release-77-1` GitHub release. The script pins its SHA-512 from the
release's `SHASUM512.txt`:
`a47d6d9c327d037a05ea43d1d1a06b2fd757cc02a94f7c1a238f35cfc3dfd4ab78d0612790f3a3cca0292c77412a9c2c15c8f24b718f79a857e007e66f07e7cd`
(the release's `sources.md5`, `bc0132b4c43db8455d2446c3bae58898`, agrees).

## Configure

Both builds use `--enable-static --disable-shared --disable-tests --disable-samples --disable-extras
--disable-icuio --disable-layoutex --with-data-packaging=archive`: libraries only, without the parts .NET does
not use (ustdio, layout).

- **Host** (`build-host`, container clang, `-O2`): provides the tools (genrb, pkgdata, icupkg, ...) that the
  cross build runs to build the data.
- **PS5** (`build-ps5`): `CC=/opt/ps5-wrap/ps5-clang CXX=/opt/ps5-wrap/ps5-clang++`, SDK `prospero-ar` and
  `prospero-ranlib`, `CFLAGS=CXXFLAGS="-fPIC -O2"`, plus
  `--build=x86_64-pc-linux-gnu --host=x86_64-unknown-freebsd11.4 --with-cross-build=<host build>
  --disable-tools --disable-dyload --disable-renaming`.
  ICU's `config.sub` does not know `x86_64-sie-ps5`. The FreeBSD host triple selects ICU's BSD settings, and the
  SDK wrapper sets the real target. `--disable-tools` is safe: cross builds use the host tools for the data.

Configure detects: pthreads, mmap, `tzset` and `tzname` (but no `timezone` variable), `strtod_l`, `xlocale.h`, and a
2-byte `wchar_t`.

## Header configuration (prepended to `unicode/uconfig.h`)

The script adds these defines to ICU's `uconfig.h` before building. The installed headers carry them, so consumers
need no `-D` flags:

| Define | Why |
|---|---|
| `U_STATIC_IMPLEMENTATION` | Otherwise `U_EXPORT`/`U_IMPORT` become `__declspec(dllexport/dllimport)`, because the PS-family clang accepts declspec |
| `U_DISABLE_RENAMING` | `pal_icushim_internal.h` defines it itself (unless `LOCAL_BUILD`), so the libraries export `ucol_open`, not `ucol_open_77`. This works for both shim modes |
| `U_CHARSET_IS_UTF8` | No locale database on the console. The default charset is UTF-8, without calling `nl_langinfo` |
| `U_SIZEOF_WCHAR_T` = `__SIZEOF_WCHAR_T__` | `platform.h` falls back to 4, but PS5 `wchar_t` is 2 bytes |
| `U_WCHAR_IS_UTF16` (SCE only) | `umachine.h` infers it only from `__STDC_ISO_10646__`, which the SDK's headers do not define |

`linktest.cpp` checks the last three at compile time.

## Outputs (`/work/thirdparty/icu/install`)

| File | Size |
|---|---|
| `lib/libicuuc.a` | 4.8 MB (201 objects) |
| `lib/libicui18n.a` | 9.7 MB (254 objects) |
| `lib/libicudata.a` | 1 KB: the stub. It defines only an empty `icudt77_dat`, which archive mode still needs at link time |
| `share/icu/77.1/icudt77l.dat` | **31.9 MB** (31,895,376 bytes): full, unfiltered ICU data |
| `include/unicode/*.h` | 5.2 MB |

Link order: `-licui18n -licuuc -licudata`. The `clang++` driver adds `-lc++ -lc++abi -lunwind`; a link through the
C driver needs them explicitly. The pthread functions come from `libkernel_web`.

Point ICU at the data with `ICU_DATA` or `u_setDataDirectory(dir)` (the directory containing `icudt77l.dat`), or
with `udata_setCommonData`. The compiled-in default data path is the build-volume path, which does not exist on the
console. .NET's `pal_icushim_static.c` reads the whole file into `malloc`ed memory (about 32 MB) and calls
`udata_setCommonData`. The `u_setDataDirectory` path maps the file instead. An `ICU_DATA_FILTER_FILE` could shrink
the data a lot.

## Link test

`linktest.cpp` → `/work/thirdparty/icu/linktest.elf` (PIE, 4.4 MB; 3.4 MB stripped). It calls `u_setDataDirectory`,
`u_init`, `ucol_open("de")` with `ucol_strcoll`, `unum_open`/`unum_formatDouble` for `de-DE`, and
`ucal_getDefaultTimeZone`. It links with no undefined symbols; lld fails on any undefined symbol, which was checked.
It is built only and not run. It takes the data directory as `argv[1]` (default `/data/icu`).

Nothing is stubbed. No libc functions were missing. Disabled: dynamic loading and plugins, tools, ustdio, layoutex,
and symbol renaming. Time zone at run time: ICU reads `TZ` and `/etc/localtime`, then falls back to matching
`tzname`/offset. The console probably has neither of the first two, so set `TZ` if the default zone matters.
