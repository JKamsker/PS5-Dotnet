# The CoreCLR port

**Status (2026-12-10):** .NET 10.0.16 runs on the PS5 as an ordinary payload, with CoreCLR and the JIT, as a
Checked or a Release runtime. Apps can also be published with NativeAOT as their own payload ELF
([docs/nativeaot.md](../docs/nativeaot.md)): `samples/hello` and the ASP.NET Core `samples/web` run that way.
- `samples/hello` passes every step: JIT, LINQ, managed exceptions, hardware faults turned into
  NullReferenceException and DivideByZeroException, GC, threads, async, file IO and TCP.
- `samples/web` (ASP.NET Core minimal APIs on Kestrel) serves requests to the LAN. It shuts down cleanly with
  `POST /shutdown` when a token is configured (`env.SHUTDOWN_TOKEN=...`, sent as the `X-Shutdown-Token` header), or
  after `env.RUN_SECONDS=...`. `GET /version` shows which build of the app runs (see `app-swap-demo.sh`).
- `samples/conformance` runs **161 checks on the console**. All pass except the active-TCP-listener list (see "Known
  gaps"); the named `Mutex` works since `ps5syscalls.c` (2026-12-10). Groups:
  - platform: crypto and TLS (static OpenSSL 3.5), ICU cultures/collation/IDN (static ICU 77), IANA time zones,
    process info, file IO and times, FileSystemWatcher, memory-mapped files, sockets, HttpClient/HttpListener, HTTPS,
    named and anonymous pipes, named `Mutex`, signals, P/Invoke into libc, EventListener;
  - **plugins**: `AssemblyLoadContext` + `AssemblyDependencyResolver` load separately built plugins with their own
    NuGet dependency and satellite resources; reflection, generics, async across the boundary; collectible unload;
    v1 → v2 swap; `LoadFromStream`; Roslyn compiling and running C# on the console;
  - **dynamic code**: `Expression.Compile`, `DynamicMethod`, `AssemblyBuilder` (Run and RunAndCollect),
    `PersistedAssemblyBuilder`, the `dynamic` binder;
  - **aspnet**: minimal APIs, MVC, model binding and validation, Razor views and pages, Blazor SSR and an
    InteractiveServer circuit, SignalR (WebSockets, streaming), WebSockets with permessage-deflate, SSE, HTTP/2,
    static files, response compression;
  - **stress** (parallel GC churn, thread pool, timers, finalizers) and **perf** (on-console load test).
- Results, Checked vs Release, are under "Results" below.

## Layout

| Path | What |
|---|---|
| `runtime/` | `dotnet/runtime` at tag `v10.0.16` (e90aefe1c), with the PS5 changes applied (not committed) |
| `patches/dotnet-runtime-v10.0.16-ps5.patch` | All runtime changes as one patch (64 files, new files included) |
| `build-env/` | Docker image `ps5-dotnet-port`: Ubuntu 24.04, clang/lld/cmake, ps5-payload-sdk v0.45, ICU headers, `ps5-clang` wrapper |
| `thirdparty/openssl/`, `thirdparty/icu/` | Static OpenSSL 3.5.10 and ICU 77.1 for the payload (`build.sh`, link test, notes). Output in the build volume under `/work/thirdparty` |
| `stage-data.sh` | Stage the data a payload lacks into `../out/dotnet`: `zoneinfo/`, `ssl/cert.pem` (Mozilla CA bundle), `icu/icudt77l.dat` |
| `dock.sh` | Run any of the scripts below in the container (from Git Bash): `port/dock.sh stage.sh` |
| `sync.sh` | Bring the build volume's copy of `runtime/` up to date. Only files git lists as changed cross the Windows mount |
| `build-clr.sh`, `ninja-k.sh` | Configure the native build; build targets with ninja |
| `build-managed.sh` | Build CoreLib and the shared framework for `freebsd-x64` |
| `stage.sh` | Build `ps5host` and copy the host and framework to `../out/` |
| `crossgen.sh`, `crossgen-app.sh` | Compile the framework, ASP.NET Core and apps to ReadyToRun for `freebsd-x64` with the official crossgen2 10.0.16 |
| `deploy.py`, `wfm.py` | Upload the framework/apps/data, write the host config, run the host, stream its log, kill it (`wfm.py`: Web File Manager client) |
| `tests/` | Host unit tests that run on the PC: `port/dock.sh tests/run-host-tests.sh` (component dependency resolution, runtimeconfig reader) |
| `run-suite.sh` | One full conformance run on the console plus a LAN load test from the PC: `port/run-suite.sh release 20` |
| `soak.sh` | Long run of `samples/web` under LAN load, sampling `/info` once a minute: `port/soak.sh release 30` |
| `build-aot.sh`, `publish-aot.sh`, `aot/` | NativeAOT: runtime libraries and ILCompiler into `../out/aot`; publish a project as one payload ELF (`aot/ld.sh` links it, `aot/ps5aot.targets` hooks the publish). See [docs/nativeaot.md](../docs/nativeaot.md) |
| `app-swap-demo.sh` | Update an app by replacing only its files: builds `samples/web` as app-v1, then app-v2, and prints `GET /version` after each |

## Build from scratch

```bash
# 0. Source + patch
git clone --depth 1 --branch v10.0.16 https://github.com/dotnet/runtime port/runtime
git -C port/runtime -c core.autocrlf=false apply ../patches/dotnet-runtime-v10.0.16-ps5.patch

# 1. Build image (once)
docker build -t ps5-dotnet-port port/build-env

# 1b. Static OpenSSL and ICU, linked into ps5host (once, ~1 min each)
port/dock.sh thirdparty/openssl/build.sh
port/dock.sh thirdparty/icu/build.sh

# 2. Native runtime: configure once, Checked flavor. The first run on a fresh volume copies the whole tree (~80 s).
port/dock.sh build-clr.sh          # the full build stops at NativeAOT vxsort targets; that is expected, they are not needed
# 3. CoreLib + framework (~4 min)
port/dock.sh build-managed.sh
# 4. Host + staging into out/ (2 s if nothing changed; well under a minute after a runtime edit).
#    Run it after build-managed.sh: it is also what copies the rebuilt libraries into out/dotnet/shared.
port/dock.sh stage.sh
# 4b. Time zones, CA certificates, ICU data -> out/dotnet/{zoneinfo,ssl,icu}
port/dock.sh stage-data.sh

# 4c. Optional Release runtime, side by side with Checked (own obj dir, own CoreLib):
FLAVOR=Release port/dock.sh build-clr.sh        # stops at the vxsort targets, like Checked
FLAVOR=Release port/dock.sh build-managed.sh
FLAVOR=Release port/dock.sh stage.sh            # -> out/ps5host-release.elf, out/dotnet/release/System.Private.CoreLib.dll

# 4d. ReadyToRun (after both stage.sh runs; ~30 s): framework + Checked CoreLib, ASP.NET Core, Release CoreLib
port/dock.sh crossgen.sh                        # -> out/dotnet/{shared,aspnetcore,release}-r2r
port/crossgen-app.sh samples/web/out web        # an app, plugins/ included -> out/apps/web-r2r
```

ReadyToRun uses the official `microsoft.netcore.app.crossgen2.linux-x64` package of the same version (downloaded into
the build volume on first use) with `--targetos:freebsd`. The ASP.NET Core assemblies arrive as Linux ReadyToRun
images; crossgen2 compiles their IL again for FreeBSD. An assembly crossgen2 rejects is copied unchanged and runs on
the JIT.

Builds run in the docker volume `ps5-dotnet-work`, a Linux filesystem; Windows bind mounts are far too slow for a
build. The source tree stays on Windows, read-only at `/src`. `dock.sh` writes `git status` of `runtime/` to
`port/.sync-list`, and `sync.sh` copies only those files, plus the previous list's, so reverted files are restored.
Set `SYNC_FULL=1` after switching the runtime checkout, or when files were deleted. Other commands:
`port/dock.sh ninja-k.sh <targets>`, and `DOCK_TTY=1 port/dock.sh bash` for a shell.

```bash
# 5. ASP.NET Core: the official linux-x64 runtime pack, used as is (see the "Images" row below)
curl -L -o aspnet.nupkg https://api.nuget.org/v3-flatcontainer/microsoft.aspnetcore.app.runtime.linux-x64/10.0.16/microsoft.aspnetcore.app.runtime.linux-x64.10.0.16.nupkg
unzip -o aspnet.nupkg 'runtimes/linux-x64/lib/net10.0/*' -d aspnet && cp aspnet/runtimes/linux-x64/lib/net10.0/*.dll out/dotnet/aspnetcore/
```

## Deploy and run

```bash
python port/deploy.py framework                  # out/dotnet/shared     -> /data/dotnet/shared     (453 files)
python port/deploy.py aspnetcore                 # out/dotnet/aspnetcore -> /data/dotnet/aspnetcore (141 files)
python port/deploy.py data                       # zoneinfo/ (1.3 MB), ssl/ (170 KB), icu/ (32 MB) -> /data/dotnet
python port/deploy.py app samples/web/out web    # -> /data/dotnet/apps/web
python port/deploy.py conf web aspnetcore=1      # writes /data/dotnet/ps5host.conf
python port/deploy.py run 3600                   # sends out/ps5host.elf to elfldr :9021, streams the log (TCP :5100)
python port/deploy.py release                    # Release CoreLib -> /data/dotnet/release (once per build)
python port/deploy.py r2r                        # ReadyToRun builds -> /data/dotnet/{shared,aspnetcore,release}-r2r (~50 s)
python port/deploy.py conf web aspnetcore=1 r2r=1   # ...and use them (an IL-only app works too; R2R apps: crossgen-app.sh)
FLAVOR=release python port/deploy.py run 3600    # the same app on the Release runtime (out/ps5host-release.elf)
curl http://$PS5_HOST:5000/info
curl -X POST -H "X-Shutdown-Token: $TOKEN" http://$PS5_HOST:5000/shutdown   # if env.SHUTDOWN_TOKEN is set; or: python port/deploy.py kill
```

`deploy.py` starts the Web File Manager for uploads and stops it again afterwards. Uploads skip files the console
already has (same size, written after the local file changed); `DEPLOY_FORCE=1` sends everything. `app` always
uploads its top-level files every time and subfolders (e.g. `plugins/`) only when changed. Failed uploads are
retried, reloading the file manager if it exited. If elfldr is not listening on :9021, `run` uploads the host ELF to
`/data/pldmgr/payloads/ps5dotnet/` and starts it through the Payload Manager (`loadpayload`) instead.

### Installed apps and launchers

The framework folders are the installed runtime, as on a PC; `ps5host.elf` plays the part of `dotnet`. Installed
apps start by name, from the PC or from the console's own menu, and nothing but the app is uploaded:

```bash
dotnet publish samples/web -c Release -o out/apps/web -p:UseAppHost=false
port/dock.sh launcher/build.sh                    # once: the launcher payload (out/launcher.elf, 110 KB)
python port/deploy.py install-app out/apps/web web aspnetcore=1
python port/deploy.py start web 600               # or pick "web" in the Payload Manager (folder dotnet-apps)
python port/deploy.py apps                        # installed launchers
```

`install-app` uploads the app to `/data/dotnet/apps/<name>`, writes its own config there (`<name>.conf`, plus
`<name>.release.conf` for the Release host), uploads `ps5host.elf` to the Payload Manager folder if the console's copy
is not current, and installs a launcher, `/data/pldmgr/payloads/dotnet-apps/<name>.elf`. The launcher
(`port/launcher/launcher.c`) does not contain the runtime. It writes the app's config path to
`/data/dotnet/launch.req` and asks the Payload Manager on loopback to start the installed host. The host takes that
request once, and only if it is less than a minute old, so a failed launch cannot redirect a later start; without one
it reads `/data/dotnet/ps5host.conf` as before. When a launch fails, the launcher shows a console notification.
`deploy.py install-app` writes the app's paths into its copy of the launcher, so one build serves every app.
Installed apps log to `/data/dotnet/logs/<name>.log` and wait 5 s for a log client on :5100 (`deploy.py start`
connects within that time).

[`port/ide.py`](ide.py) wraps publish, `install-app` and `start` for IDE run configurations: see
[docs/debugging.md](../docs/debugging.md).

**The console rests itself about 5 minutes after a network wake** (firmware behaviour, see PsPsPs5
`docs/ps5-wake.md`), and the payloads stop with it. Plan console work in such windows, or pick up the controller.

### `ps5host` config (`/data/dotnet/ps5host.conf`, `key=value`)

| Key | Default | Meaning |
|---|---|---|
| `app` | — | Path of the app's main `.dll`. The host `chdir`s to its folder, which becomes the ASP.NET content root |
| `framework` | `/data/dotnet/shared` | Framework folders separated by `:`. The first one holds CoreLib |
| `log_listen` / `log_wait_s` | — / 20 | Serve stdout/stderr on this TCP port; wait this long for a client |
| `log_tcp` / `log_file` | — | Alternatives: connect out to `host:port`, or append to a file |
| `memory_mb` | 3072 | What the GC treats as physical memory |
| `heap_hard_limit_mb` | 512 | `System.GC.HeapHardLimit` |
| `gc_region_range_mb` | 2 × limit | `System.GC.RegionRange`. The GC otherwise reserves 5 × the limit, and that reservation fails |
| `env.NAME=value` | — | Environment for the runtime, e.g. `env.DOTNET_gcServer=1`, `env.PAL_DBG_CHANNELS=+all.ERROR` |
| `prop.NAME=value` | — | Extra runtime properties; they override the app's `runtimeconfig.json` `configProperties`, which the host reads (`InvariantGlobalization`, GC settings, feature switches) |
| `tmp_dir` | `<root>/tmp` | `TMPDIR` (root = parent of the first framework folder, normally `/data/dotnet`) |
| `timezone` | console offset | `TZ`, e.g. `Europe/Vienna`. Without it the console's UTC offset becomes a fixed `Etc/GMT±N` zone (no DST rules) |
| `culture` | console language | `LANG`, e.g. `de-DE` |
| `hostname` | `ps5` | `HOSTNAME`, i.e. `Environment.MachineName` and `Dns.GetHostName` (the console has none) |
| `arg=...` | — | App arguments, repeatable |

After `ps5host.conf` the host reads `ps5host.<flavor>.conf` (`checked` or `release`) if it exists, so one config
serves both runtimes. The overlay's settings win: its `arg=` lines, if it has any, replace the base's, and `env.X` or
`prop.X` replace a value of the same name. Lines may be of any length. `deploy.py conf` writes `ps5host.release.conf` with
`framework=/data/dotnet/release:<framework>`: the Release CoreLib must match the Release runtime, and the first
framework folder that has an assembly wins.

The host also sets these unless the config sets them with `env.`: `HOME=<root>/home`, `TZDIR=<root>/zoneinfo`,
`ICU_DATA=<root>/icu`, `SSL_CERT_FILE=<root>/ssl/cert.pem` (each only if present), and
`DOTNET_NAMED_PIPE_DIR=/system_tmp/dotnet-pipes`. Without ICU data it runs globalization-invariant.

## What the patch changes, and why

Most of these were found by running on the console. The probe results are in `../ps5-dotnet-viability.md`.
The NativeAOT runtime's changes (`src/coreclr/nativeaot`, `PS5_NATIVEAOT` in the host) are listed in
[docs/nativeaot.md](../docs/nativeaot.md#runtime-changes-for-nativeaot).

**Build system.** `CLR_PS5=1` together with `PS5_PAYLOAD_SDK` selects a FreeBSD cross build. That build uses the
SDK compiler through `/opt/ps5-wrap/ps5-clang` and defines `TARGET_PS5`, `FEATURE_EMULATED_TLS`, `_WITH_GETLINE`
and `_WITH_DPRINTF`. These are skipped:
- Net.Security natives: no GSSAPI (Negotiate/Kerberos);
- System.IO.Ports;
- singlefilehost;
- vxsort: the SDK compiler only exposes AVX-512 intrinsics for SCE targets with `-mavx512*`.

**ps5host** (`src/coreclr/hosts/ps5host`) is a static payload ELF linking coreclr, the JIT, gcinfo, System.Native,
Compression, Globalization (with static ICU) and Cryptography (with static OpenSSL; built without the
distro-agnostic `dlopen` shim). P/Invokes into those libraries go through `PINVOKE_OVERRIDE`.
- `ps5env.cpp` sets the platform defaults listed above; `runtimeconfig.cpp` reads the app's runtime properties.
- `ps5compat.c` supplies what the SDK libc lacks: getline/getdelim, waitid, the getgrent family and
  `dl_iterate_phdr`.
- `ps5syscalls.c` replaces 22 of the SDK libc's **raw syscall stubs**, every one that the runtime, System.Native,
  ICU or OpenSSL reference (list: `ps5syscalls.list`, read by this CMakeLists and by the NativeAOT link), linked in
  with `-Wl,--wrap`. The SDK implements about 230 libc functions as a bare `syscall` instruction that ignores the carry
  flag: a failed call returns the error number as its result and leaves `errno` alone, so `openat` failing with
  ENOENT returns "fd 2". The wrappers check the flag and return -1 with `errno` set. `fork` and `vfork` fail with
  ENOSYS without calling the kernel: the console dropped off the network the moment a NativeAOT payload forked
  (2026-12-10), and a child could not run anything anyway. `umask` (cannot fail) and `posix_fadvise` (returns the error
  number by design) stay as they are.
- Before the runtime starts, the host reopens fds 0–2 if they are closed, because a payload starts without them.
- `componentdeps.cpp` answers the `libhostpolicy` P/Invokes behind `AssemblyDependencyResolver`
  (`corehost_resolve_component_dependencies`, `corehost_set_error_writer`). It reads the plugin's `.deps.json`:
  runtime assets, `runtimeTargets` for freebsd/unix RIDs, native folders, satellite folders; without a `.deps.json`
  every `*.dll` beside the plugin is used. Errors use hostpolicy's codes and messages.
- `crashreport.cpp` reports a fatal signal the runtime does not handle (signal, fault address, registers, a
  frame-pointer walk and an anchor address for `addr2line`) before the payload exits with 128 + signal. Without it, a
  crashed payload just stops logging.
- The host exports `PS5HOST_START_MS` and logs `runtime initialized after N ms`; apps can report their own startup
  time from it (the conformance serve mode does).

| Area | Change | Reason |
|---|---|---|
| Signals | `context.h`: mcontext at ucontext **+0x30**, FXSAVE at **+0x140** | PS5 `ucontext_t` differs from FreeBSD's (measured by `native/probes/ctxprobe2`) |
| TLS | `INLINE_GETTHREAD` calls a helper; no TLS-index fast paths in `asmhelpers.S`/`threadstatics.cpp` | `thread_local` is emulated (`__emutls`) |
| CPUs | `minipal/ps5.h`: 8-byte `cpuset_getaffinity`, mask `0xea00` → `ProcessorCount=5`; no GC thread affinity | The SDK's 32-byte cpuset gives ERANGE |
| Memory | GC physical memory from `DOTNET_PS5_MEMORY_MB` (set by the host) | `hw.physmem` returns 0 |
| Threads | Default thread stack 1.5 MiB (same as musl) | **PS5 default pthread stack is 64 KiB.** `TryEnsureSufficientExecutionStack` (needs 128 KiB) then always fails, and DI's `StackGuard` hangs ASP.NET's first request (`native/probes/stackprobe`) |
| Files | `dup` + `FD_CLOEXEC` instead of `F_DUPFD_CLOEXEC` | That returns EOPNOTSUPP on the PS5 |
| Files | No assert for unknown file-system names (`pal_io.c`) | e.g. `pfs`; "unknown" is a valid answer |
| Process | Exe path from `DOTNET_PS5_EXE_PATH`; no process start-time key | `kern.proc.pathname` and `KERN_PROC_PID` fail |
| Net | FreeBSD 11 `xinpcb` layout | SDK headers are FreeBSD 11.4 |
| Images | Linux/macOS/NetBSD/SunOS **ReadyToRun images load as IL** (`pedecoder.*`, `readytoruninfo.cpp`); their copies stay non-executable (`peimagelayout.cpp`) | Official ASP.NET packs ship only foreign-OS R2R. The PS5 kernel intermittently refuses RW→RX `mprotect` on those copies (EPERM, which surfaced as "Incorrect function" load failures) |
| JIT memory | `minipal_ps5_mprotect`/`minipal_ps5_mmap` (`minipal/ps5.h`) retry EPERM up to 8 times (1, 2, 3… ms apart), used for committing double-mapped code pages, thunk templates, and the PAL's `VirtualAlloc(MEM_COMMIT)`/`VirtualProtect`; each retry is logged (`ps5: mprotect(...) refused (EPERM), retrying`) | The kernel now and then refuses to make a page executable and accepts the identical call ~1 ms later: 4–9 times in a 3-minute conformance run, every time on the 2nd attempt. Before, a refused commit of a new code heap's first page killed the runtime (`CreateCodeHeap` assert `heapSize >= initialRequestSize` on Checked, out of memory on Release). `native/probes/execprobe` committed 1 GiB of executable memory five ways (RWX, reserve+RX, shm double mapping) without hitting a limit, so it is not a quota |
| Names | `pthread_set_name_np` | No `pthread_setname_np` |
| Process | `GetProcInfo`: `KERN_PROC_PROC` for all processes, `KERN_PROC_PID` without threads as fallback; entries repacked by `ki_structsize`; `WorkingSet` = `ki_rssize` × page size | `KERN_PROC_ALL` and `KERN_PROC_PID\|INC_THREAD` → ENOENT; the kernel's `kinfo_proc` is 1096 bytes, the SDK's 1088; `ki_rssize` is in pages (upstream multiplied nothing) |
| Files | `HAVE_FUTIMENS`/`HAVE_UTIMENSAT` forced off (`futimes` used) | They returned 3 / 13 with errno 0, so `File.Copy` hit an assert (`native/probes/sysprobe`): the SDK's raw stubs returning an error number (see `ps5syscalls.c`; now fixed, the switch stays) |
| Files | **inotify emulation** `pal_inotify_ps5.c`: a pipe fed by a thread that rescans watched directories every 250 ms | No inotify in the kernel; `FileSystemWatcher` now works unchanged (create/change/rename/delete) |
| Files | `msync`: retry without `MS_INVALIDATE` on EBUSY | The kernel refuses `MS_INVALIDATE` (`ipcprobe`); `MemoryMappedView.Flush` passes it |
| IPC | `DOTNET_NAMED_PIPE_DIR` overrides the named-pipe socket folder | Unix sockets bind on `/system_tmp` (tmpfs) but not on `/data` (EOPNOTSUPP) |
| IPC | Global-scope shared memory (named `Mutex` with `Global\`) under `/system_tmp/` instead of `/tmp/` (`pal.cpp`) | A payload has no `/tmp`. User-scope named mutexes use `$HOME` as on FreeBSD |
| Interop | `libc`, `libm`, `libpthread`, `libdl`, `libkernel*`... load as `dlopen(NULL)` (`pal/src/loader/module.cpp`) | A payload can't `dlopen` system libraries by name; the global handle finds their exports |
| Net | `net.inet.*.pcblist` loops stop on errors other than ENOMEM; missing `/etc/resolv.conf` (no `/etc` at all) is "no DNS info" | The sysctls don't exist (ENOENT looped forever); `DirectoryNotFoundException` wasn't caught |
| Names | `gethostname` → `$HOSTNAME` when empty | The console has no host name |
| Globalization | Static ICU; `pal_icushim_static.c` points ICU at `$ICU_DATA` and maps the archive | No ICU on the console |

Host defaults: `DOTNET_hostBuilder__reloadConfigOnChange=false`. FileSystemWatcher works now, but every watcher is a
polling thread, so config reload stays opt-in (`env.DOTNET_hostBuilder__reloadConfigOnChange=true`).

## Results

Console runs of 2026-12-10, from `port/run-suite.sh <flavor> 20` (logs in `../out/suite-*.log`, not committed). Both
runtimes use the same Release framework libraries; only coreclr, the JIT and CoreLib differ. No ReadyToRun: every
method is JIT-compiled. The payload gets 5 CPUs, a 512 MiB GC heap limit, workstation GC.

| | Checked | Release |
|---|---|---|
| Host start → runtime initialized | 761 ms | **245 ms** |
| Host start → Kestrel listening (conformance serve mode) | 5.6 s | **1.3 s** |
| First request over the LAN (cold `/plaintext`) | 3.7 s | **0.76 s** |
| LAN `/plaintext`, 32 connections, 20 s, from a PC | 6 759 req/s, p50 4.4 / p95 6.5 / p99 7.5 ms | 7 194 req/s, p50 4.3 / p95 6.2 / p99 7.1 ms |
| LAN `/json` | 6 437 req/s, p99 10.2 ms | 7 380 req/s, p99 7.0 ms |
| On-console loopback `/plaintext` (perf group, 32 connections, 10 s) | 14 404 req/s, p99 13.6 ms | **43 957 req/s**, p99 6.0 ms |
| On-console loopback `/json` | 14 075 req/s, p99 13.8 ms | **48 989 req/s**, p99 5.8 ms |
| Errors under load | 0 | 0 |
| Roslyn: compile + run a C# snippet on the console | 39.9 s | 9.9 s |
| GC pause total, start through the stress group (~0.9–1 GiB allocated) | 4.1 s | 1.4 s |
| Conformance | 157 / 159 | 157 / 159 |

The LAN numbers are bound by the network round trip, not the console: 32 closed-loop connections at ~4.3 ms each
allow ~7 400 req/s, and both runtimes sit there. The loopback numbers are the console's capacity (client and
server share its 5 CPUs). Working set at the start of the ASP.NET group: 303 MiB Checked, 163 MiB Release; at the end
of the run: 398 MiB / 231 MiB. The Release `/plaintext` run had one 236 ms outlier (max); p99 stayed at 7.1 ms.

**With ReadyToRun** (`crossgen.sh`: framework, ASP.NET Core and the app compiled for freebsd-x64; `conf ... r2r=1`),
Release runtime, same suite:

| | JIT only | ReadyToRun |
|---|---|---|
| Host start → runtime initialized | 245 ms | 234 ms |
| Host start → Kestrel listening | 1.3 s | **0.54 s** (0.45 s in a shorter run) |
| First request over the LAN (cold `/plaintext`) | 0.76 s | **0.24 s** |
| On-console loopback `/plaintext` / `/json` | 43 957 / 48 989 req/s | 45 642 / **59 958** req/s |
| LAN `/plaintext` / `/json` | 7 194 / 7 380 req/s | 7 380 / 7 199 req/s (round-trip bound) |
| Roslyn compile + run (plugin, collectible ALC: JIT either way) | 9.9 s | 6.3 s |
| Exec-page EPERM retries in the run | 2–9 | 5 |

That run passed 158 of 160 checks; the two failures were the TCP listeners and the named `Mutex`, which was fixed
right after (see `ps5syscalls.c`) and passes in the IPC group on its own.

App update without touching the host or framework (`port/app-swap-demo.sh release`): only the app folder's 6 files
are uploaded, and `GET /version` changes from `{"build":"app-v1","mvid":"d40785f2-…"}` to
`{"build":"app-v2","mvid":"4be1fffa-…"}`. Plugins swap in-process too (conformance "swap code: unload v1, load v2").

## Known gaps

Conformance (`samples/conformance`, run with `python port/deploy.py conf conformance` + `run`; `env.CONFORMANCE_ONLY=ipc`
picks groups, `env.CONFORMANCE_STACKS=1` prints full exceptions):
- **Active TCP listeners / connections** (`IPGlobalProperties`) throw: the kernel has no `net.inet.tcp.pcblist`.
- **Unix domain sockets on `/data`**: EOPNOTSUPP. Bind them under `/system_tmp` (named pipes already go there).
- **`mkfifo`** fails with EOPNOTSUPP (before `ps5syscalls.c` it returned 45, the error number, as its result).

Other:
- **Unexplained silent stops:** in 2 of 8 full-suite runs since the retry fix (once Checked during the crypto group, once Release after
  the ASP.NET group) the payload stopped without any message. That was before the crash reporter existed; the next
  one should be reported in the log. If nothing is reported, the kernel killed the process (SIGKILL).
- **`Process.Threads`** lists 1 thread: the kernel refuses `KERN_PROC_PID | KERN_PROC_INC_THREAD`.
- **ReadyToRun in plugins:** code in a collectible `AssemblyLoadContext` runs on the JIT even from an R2R image
  (CoreCLR does not use R2R code for collectible assemblies), so Roslyn in the plugin check still takes ~6 s.
- **Soak test:** `port/soak.py <minutes> [jit|aot]` runs `samples/web` under repeated LAN load and samples memory and
  GC counts. After a network wake the console rests itself after ~5 minutes, so longer runs need a console woken by
  hand, or a wake command in `PS5_KEEPAWAKE_CMD`.
- **Child processes:** `execve` only runs signed programs, so `Process.Start` throws (`Win32Exception`, EACCES).
- **DNS** has no `/etc/hosts` or `/etc/resolv.conf`; only `localhost` was tested (conformance stays on loopback).
- **Kerberos/Negotiate** and serial ports are not built.
- **Unknown file-system type** shows as "unknown" in `DriveInfo`.
- **Debugging:** managed debugging of JIT apps works on the console: a TCP transport in the runtime, and on the PC
  PS5-target `mscordbi`/DAC plus a patched netcoredbg ([port/debugger/](debugger)). See
  [docs/debugging.md](../docs/debugging.md). No `createdump`.
  `dotnet-trace`, `dotnet-counters`, `dotnet-stack` and `dotnet-gcdump` work over TCP (same page). Diagnose with PAL tracing (`env.PAL_DBG_CHANNELS`,
  `env.PAL_API_TRACING=stderr`) and probe apps like `samples/webprobe`. That probe interrupts a blocked request
  thread to get a stack trace. A native crash is logged by the host (`ps5host: fatal signal ...`, registers and
  frames; try it with `env.CONFORMANCE_CRASH=native`). The host loads at `0x200000000` (the `anchor` line shows it:
  anchor minus `InstallCrashReporter`'s link address), JIT code lives around `0x18…`, libc at `0x8…`. Symbolize host
  frames in the container; `llvm-symbolizer` finds `ps5host.dbg` beside the unstripped ELF:
  `llvm-symbolizer --obj=/work/runtime/artifacts/obj/coreclr/freebsd.x64.Release/hosts/ps5host/ps5host -f -C 0x858a4`
  (address minus `0x200000000`, minus 1 for return addresses).
