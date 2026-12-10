# NativeAOT on the PS5

NativeAOT is a third way to publish, next to the JIT and ReadyToRun. The app, the runtime and the native libraries
are compiled ahead of time and linked into **one payload ELF per app**. Nothing is installed on the console besides
that ELF, its config file and the app's content files. There is no JIT at run time.

| | JIT / ReadyToRun (`ps5host`) | NativeAOT |
|---|---|---|
| On the console | one host ELF + the framework in `/data/dotnet/shared` + your IL | one ELF per app (`hello` 2.8 MB, the ASP.NET sample 28.5 MB, stripped) |
| Launch → Kestrel listening | 1.3 s / 0.54 s | **0.18–0.21 s** |
| First request from the LAN (cold) | 0.76 s / 0.24 s | **20–31 ms** |
| Working set of the web sample after a load test | – | 40 MiB |
| Plugins, Roslyn, `Expression.Compile` to IL, `AssemblyBuilder` | ✅ | ❌ (no JIT; expressions are interpreted) |
| Updating an app | upload its IL | upload a new ELF |

The idea comes from [SharpProspero](https://github.com/SvenGDK/SharpProspero), which runs NativeAOT C# on the PS5
with the stock linux-x64 runtime, its own ELF linker and a compatibility shim. Here the NativeAOT runtime is the
FreeBSD one, built from the same patched `dotnet/runtime` source as `ps5host`. So an AOT app gets the same PS5 fixes
(signals, CPUs, memory, System.Native, static OpenSSL and ICU) and the same config file format.

## Usage

```bash
# Once, after the normal runtime build (port/README.md, steps 0-2): NativeAOT runtime libraries, the start code,
# the managed AOT CoreLib (~10 min the first time) and ILCompiler 10.0.16 -> out/aot/
port/dock.sh build-aot.sh

# Per app: ILC for freebsd-x64, linked with the payload SDK -> out/apps/<name>-aot/<name>.elf
port/publish-aot.sh samples/web web

# Upload the app's content files and its config, then start the ELF and stream its log
python port/deploy.py aot out/apps/web-aot web env.RUN_SECONDS=600
python port/deploy.py run-aot web 600
```

`publish-aot.sh <project dir> <name> [extra dotnet publish args]` works for any project that publishes with
`PublishAot=true` without warnings on Linux. The ELF reads its config from `/data/dotnet/aot/<name>/<name>.conf`
(the path is compiled in) and runs with that folder as its current directory and content root. The config keys are
the ones of `ps5host.conf` ([port/README.md](../port/README.md#ps5host-config-datadotnetps5hostconf-keyvalue)),
except `app`, `framework` and `prop.*`: there is nothing to load, and runtime properties are compiled in from the
project. `deploy.py aot` writes `log_listen=5100`, `log_wait_s=20` and a log file under `/data/dotnet/logs`, plus
any `key=value` pairs you pass.

The unstripped ELF goes to `out/apps/<name>-aot-symbols/<name>.elf`. A crash report from the console symbolizes with
`llvm-symbolizer --obj=<that file> <address - 0x200000000>` (in the container).

## How it is built

- `build-aot.sh` builds the NativeAOT targets of the configured FreeBSD runtime tree:
  - the runtime (`libRuntime.WorkstationGC.a`, `libRuntime.ServerGC.a`, the vxsort-free variants);
  - the bootstrapper, the native libraries (System.Native, compression, globalization, crypto) and zlib/brotli;
  - `libps5aot.a`: `ps5host` compiled with `PS5_NATIVEAOT`, which provides `main()`.
  It also builds the managed AOT CoreLib (`clr.nativeaotlibs`) and downloads `runtime.linux-x64.Microsoft.DotNet.ILCompiler`.
- `publish-aot.sh` runs `dotnet publish -r linux-x64 -p:PublishAot=true` in the container with:
  - `_targetOS=freebsd`: ILC compiles for FreeBSD;
  - `IlcSdkPath` and `IlcFrameworkPath` pointing at `out/aot`;
  - the link step replaced by `port/aot/ld.sh`.
  The RID stays `linux-x64` because no freebsd runtime packs exist; `port/aot/ps5aot.targets` rewrites the
  `RuntimeInformation.RuntimeIdentifier` it bakes in to `freebsd-x64`.
- `ld.sh` links with the payload SDK's clang. It:
  - removes the libraries and flags a payload has no use for (`-ldl`, `-lrt`, `-lm`, version scripts, `-fuse-ld`);
  - links the SDK's default linker script before the targets' `__modules` section script;
  - adds `libps5aot.a`, static ICU and OpenSSL, and the same `--wrap` list as `ps5host` (`ps5syscalls.c`);
  - compiles the config path into the ELF.
- `main()` in `ps5host.cpp` (`PS5_NATIVEAOT`) does what `ps5host` does before it starts CoreCLR:
  - reads the config, opens the log and installs the crash reporter;
  - sets the environment (`DOTNET_GCHeapHardLimit`, `TMPDIR`, `TZ`, `ICU_DATA`...);
  - calls the bootstrapper's `__ps5_nativeaot_main` on a new thread with a 16 MiB stack.

## Runtime changes for NativeAOT

These are part of `port/patches/dotnet-runtime-v10.0.16-ps5.patch` and apply only to `TARGET_PS5`.

| File | Change | Reason |
|---|---|---|
| `Runtime/unix/NativeContext.cpp` | mcontext at ucontext **+0x30** | Same layout difference as CoreCLR's `context.h` |
| `Runtime/unix/PalUnix.cpp` | CPU count from the PS5 affinity mask | Same as CoreCLR: 5 usable cores |
| `Runtime/unix/PalUnix.cpp` | Thread exit detected with a pthread key destructor (the Linux path) | `thread_local` destructors went through libc++abi's emulated-TLS fallback and never ran. `Thread.Join` never returned (Kestrel's shutdown hung), and exited threads stayed registered. The GC's suspension signal then most likely went to dead threads: `pthread_kill` returned EINVAL and the runtime aborted. Neither has happened since the change |
| `Runtime/unix/PalUnix.cpp` | `PalSleep` with `nanosleep` against a monotonic deadline | The SDK's `clock_nanosleep` is a bare stub for syscall 244, and the kernel answers it with ENOSYS at once (`samples/aotprobe`): the runtime's sleeps didn't sleep |
| `Runtime/RhConfig.cpp` | Default thread stack 1.5 MiB | Same as CoreCLR: the PS5 default is 64 KiB |
| `Runtime/CMakeLists.txt` | `_LIBUNWIND_IS_BAREMETAL` | The unwinder finds `.eh_frame` through `dl_iterate_phdr`, which doesn't know the payload. Bare-metal mode uses the `__eh_frame_*` symbols of the SDK's linker script |
| `Runtime/CMakeLists.txt` | `-Dlibunwind=nativeaot_libunwind` | The SDK links its own libunwind for libc++abi. The linker merged the two copies' identical template instantiations, built with different settings, and exception dispatch crashed with a null LSDA |
| `Bootstrap/main.cpp` | Entry point `__ps5_nativeaot_main` instead of `main` | `main` is the start code in `libps5aot.a` |

ILC runs without dehydration (`IlcDehydrate=false`). With dehydration, `hello` is 0.4 MB smaller but crashes in its
first GC: SIGBUS (code 3) in `gc_heap::mark_object_simple` while it scans stack roots
(`UnixNativeCodeManager::EnumGcRefs`). The faulting address is in the ELF's `.text` (offset 0x52129; the SDK's linker
script puts code at offset 0 and the `.hydrated` section last), so the GC took a code address, most likely a return
address, for an object reference and tried to set its mark bit. Why dehydration changes the stack walk is not known yet.

No `--noinlinetls` is needed: ILC inlines thread statics only for Linux and Windows targets (`ILCompiler/Program.cs`),
so for FreeBSD it already goes through the runtime's helpers, which work with emulated TLS.

## Tested on the console

- `samples/hello`: every step passes (exceptions, hardware faults as `NullReferenceException` and
  `DivideByZeroException`, 200 MB of GC churn, threads, async, file IO, TCP). The run ends after 1.4 s.
- `samples/web` with server GC:
  - 6 900 req/s on `/` and 6 150 req/s on `/info` over the LAN (32 connections, 15 s each);
  - 0 errors over 196 000 requests and 323 GCs;
  - a clean shutdown after `RUN_SECONDS`.
  The LAN numbers are bound by the network round trip, as with the JIT.
- `samples/aotprobe` (sleeps, timed waits, timers, `Thread.Join`, server GC with busy threads, closing a socket
  with a pending accept) and `samples/hostprobe` (generic host and Kestrel start/stop) are the probes that found
  the thread-exit and sleep problems. Both pass. `aotprobe` also calls the SDK's `clock_nanosleep` directly: ENOSYS.

## Limitations

- No JIT: no plugins, no Roslyn, no `Reflection.Emit`. `Expression.Compile` uses the interpreter. Code with
  trimming or AOT warnings may fail at run time; fix the warnings (the web sample uses a source-generated
  `JsonSerializerContext`).
- One ELF per app: the framework is compiled into each one.
- The build needs the full runtime build first (the configured FreeBSD tree in the build volume).
- `samples/conformance` doesn't build for AOT: it tests plugins, Roslyn and dynamic code on purpose.
