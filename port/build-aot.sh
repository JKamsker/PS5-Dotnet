#!/bin/bash
# NativeAOT for the PS5 (port/dock.sh build-aot.sh): everything `publish-aot.sh` needs, staged in /out/aot.
#   1. the NativeAOT runtime (Runtime.WorkstationGC, bootstrapper, ...) from the patched source, Release;
#   2. the NativeAOT managed libraries (System.Private.CoreLib etc., "aotsdk") for freebsd-x64;
#   3. the official ILCompiler package for the same version (linux-x64 host; it targets freebsd with
#      --targetos:freebsd), unpacked once into /work/ilc.
# Needs a configured Release CoreCLR tree (build-clr.sh with FLAVOR=Release) and the freebsd shared framework
# (build-managed.sh).
set -euo pipefail
sh /src/sync.sh
version=10.0.16
rt=/work/runtime
obj=$rt/artifacts/obj/coreclr/freebsd.x64.Release
out=/out/aot

echo "== native runtime"
export CLR_PS5=1 ROOTFS_DIR="$PS5_PAYLOAD_SDK/target" TARGET_BUILD_ARCH=x64
# Runtime.VxsortEnabled needs AVX-512 headers the SDK lacks; the VxsortDisabled variant is used instead.
libs=(nativeaot/Bootstrap/base/CMakeFiles/bootstrapper.dir/__/main.cpp.o
      nativeaot/Runtime/Full/libRuntime.WorkstationGC.a nativeaot/Runtime/Full/libRuntime.VxsortDisabled.a
      nativeaot/Runtime/eventpipe/libeventpipe-disabled.a nativeaot/Runtime/Full/libstandalonegc-disabled.a
      nativeaot/Runtime/Full/libRuntime.ServerGC.a nativeaot/Runtime/eventpipe/libeventpipe-enabled.a
      nativeaot/Runtime/Full/libstandalonegc-enabled.a
      nativeaot/Bootstrap/base/libstdc++compat.a shared_minipal/libaotminipal.a hosts/ps5host/libps5aot.a
      libs-native/System.Native/libSystem.Native.a
      libs-native/System.IO.Compression.Native/libSystem.IO.Compression.Native.a
      libs-native/System.Globalization.Native/libSystem.Globalization.Native.a
      libs-native/System.Security.Cryptography.Native/libSystem.Security.Cryptography.Native.OpenSsl.a
      _deps/fetchzlibng-build/libz.a _deps/brotli-build/libbrotlienc.a _deps/brotli-build/libbrotlidec.a
      _deps/brotli-build/libbrotlicommon.a)
ninja -C "$obj" "${libs[@]}" > /work/ninja-aot.log 2>&1 \
    || { grep -E "error:|FAILED" /work/ninja-aot.log | head -30; exit 1; }

echo "== managed aotsdk"
if [ ! -f "$rt/artifacts/bin/coreclr/freebsd.x64.Release/aotsdk/System.Private.CoreLib.dll" ] || [ "${AOT_MANAGED:-0}" = 1 ]; then
    (cd "$rt" && ./build.sh -subset clr.nativeaotlibs -os freebsd -arch x64 -rc Release -lc Release /p:CrossBuild=false) \
        > /work/build-aotlibs.log 2>&1 || { grep -E "error" /work/build-aotlibs.log | head -30; exit 1; }
fi

echo "== ILCompiler $version"
ilc=/work/ilc/$version
if [ ! -x "$ilc/tools/ilc" ]; then
    # Unpacked next to the target and renamed into place, so an interrupted run is retried instead of half-used.
    rm -rf "$ilc" "$ilc.partial" && mkdir -p "$ilc.partial"
    curl -sSfL "https://api.nuget.org/v3-flatcontainer/runtime.linux-x64.microsoft.dotnet.ilcompiler/$version/runtime.linux-x64.microsoft.dotnet.ilcompiler.$version.nupkg" -o /tmp/ilc.nupkg
    (cd "$ilc.partial" && unzip -q /tmp/ilc.nupkg && chmod +x tools/ilc)
    mv "$ilc.partial" "$ilc"
fi

echo "== stage $out"
rm -rf "$out"; mkdir -p "$out/lib" "$out/framework"
for l in "${libs[@]}"; do cp "$obj/$l" "$out/lib/"; done
mv "$out/lib/main.cpp.o" "$out/lib/libbootstrapper.o"
cp /work/thirdparty/icu/install/lib/libicu{i18n,uc,data}.a /work/thirdparty/openssl/install/lib/lib{ssl,crypto}.a "$out/lib/"
# lib/ is IlcSdkPath: the NativeAOT runtime libraries and its managed assemblies (CoreLib etc.) side by side.
cp "$rt"/artifacts/bin/coreclr/freebsd.x64.Release/aotsdk/*.dll "$out/lib/"
# Freebsd framework assemblies, minus the CoreCLR CoreLib (NativeAOT brings its own, in lib/).
cp /out/dotnet/shared/*.dll "$out/framework/"
rm -f "$out/framework/System.Private.CoreLib.dll"
echo "lib: $(ls "$out/lib" | wc -l), framework: $(ls "$out/framework" | wc -l)"
