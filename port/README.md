# The CoreCLR port

**Status (2026-12-09):** .NET 10.0.16 runs on the PS5 as an ordinary payload, with CoreCLR and the JIT.
- `samples/hello` passes every step: JIT, LINQ, managed exceptions, hardware faults turned into
  NullReferenceException and DivideByZeroException, GC, threads, async, file IO and TCP.
- `samples/web` (ASP.NET Core minimal APIs on Kestrel) serves requests to the LAN.
  - It handled 1000 requests at 32 concurrent connections at ~1000 req/s, p99 49 ms, with no errors.
  - That was with a Checked runtime, every method JIT-compiled, on the payload's 5 CPUs.
  - It shuts down cleanly with `POST /shutdown`.
- `samples/conformance` checks 84 platform features on the console. **82 pass** (2026-12-09 23:15): crypto and TLS
  (static OpenSSL 3.5), ICU cultures/collation/IDN (static ICU 77), IANA time zones, process info, file IO and times,
  FileSystemWatcher, memory-mapped files, sockets, HttpClient/HttpListener, HTTPS, named and anonymous pipes,
  signals, P/Invoke into libc, EventListener. The two failures are listed under "Known gaps".

## Layout

| Path | What |
|---|---|
| `runtime/` | `dotnet/runtime` at tag `v10.0.16` (e90aefe1c), with the PS5 changes applied (not committed) |
| `patches/dotnet-runtime-v10.0.16-ps5.patch` | All runtime changes as one patch (49 files, new files included) |
| `build-env/` | Docker image `ps5-dotnet-port`: Ubuntu 24.04, clang/lld/cmake, ps5-payload-sdk v0.45, ICU headers, `ps5-clang` wrapper |
| `thirdparty/openssl/`, `thirdparty/icu/` | Static OpenSSL 3.5.10 and ICU 77.1 for the payload (`build.sh`, link test, notes). Output in the build volume under `/work/thirdparty` |
| `stage-data.sh` | Stage the data a payload lacks into `../out/dotnet`: `zoneinfo/`, `ssl/cert.pem` (Mozilla CA bundle), `icu/icudt77l.dat` |
| `dock.sh` | Run any of the scripts below in the container (from Git Bash): `port/dock.sh stage.sh` |
| `sync.sh` | Bring the build volume's copy of `runtime/` up to date. Only files git lists as changed cross the Windows mount |
| `build-clr.sh`, `ninja-k.sh` | Configure the native build; build targets with ninja |
| `build-managed.sh` | Build CoreLib and the shared framework for `freebsd-x64` |
| `stage.sh` | Build `ps5host` and copy the host and framework to `../out/` |
| `deploy.py`, `wfm.py` | Upload the framework/apps/data, write the host config, run the host, stream its log, kill it (`wfm.py`: Web File Manager client) |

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
```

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
curl http://10.0.0.148:5000/info
curl -X POST http://10.0.0.148:5000/shutdown     # or: python port/deploy.py kill
```

`deploy.py` starts the Web File Manager for uploads and stops it again afterwards. Uploads skip files the console
already has (same size, written after the local file changed); `DEPLOY_FORCE=1` sends everything. `app` always
uploads every file. Failed uploads are retried, reloading the file manager if it exited.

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

The host also sets these unless the config sets them with `env.`: `HOME=<root>/home`, `TZDIR=<root>/zoneinfo`,
`ICU_DATA=<root>/icu`, `SSL_CERT_FILE=<root>/ssl/cert.pem` (each only if present), and
`DOTNET_NAMED_PIPE_DIR=/system_tmp/dotnet-pipes`. Without ICU data it runs globalization-invariant.
| `arg=...` | — | App arguments, repeatable |

## What the patch changes, and why

Most of these were found by running on the console. The probe results are in `../ps5-dotnet-viability.md`.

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
- Before the runtime starts, the host reopens fds 0–2 if they are closed, because a payload starts without them.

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
| Names | `pthread_set_name_np` | No `pthread_setname_np` |
| Process | `GetProcInfo`: `KERN_PROC_PROC` for all processes, `KERN_PROC_PID` without threads as fallback; entries repacked by `ki_structsize`; `WorkingSet` = `ki_rssize` × page size | `KERN_PROC_ALL` and `KERN_PROC_PID\|INC_THREAD` → ENOENT; the kernel's `kinfo_proc` is 1096 bytes, the SDK's 1088; `ki_rssize` is in pages (upstream multiplied nothing) |
| Files | `HAVE_FUTIMENS`/`HAVE_UTIMENSAT` forced off (`futimes` used) | Broken stubs: return 3 / 13 with errno 0, so `File.Copy` hit an assert (`native/probes/sysprobe`) |
| Files | **inotify emulation** `pal_inotify_ps5.c`: a pipe fed by a thread that rescans watched directories every 250 ms | No inotify in the kernel; `FileSystemWatcher` now works unchanged (create/change/rename/delete) |
| Files | `msync`: retry without `MS_INVALIDATE` on EBUSY | The kernel refuses `MS_INVALIDATE` (`ipcprobe`); `MemoryMappedView.Flush` passes it |
| IPC | `DOTNET_NAMED_PIPE_DIR` overrides the named-pipe socket folder | Unix sockets bind on `/system_tmp` (tmpfs) but not on `/data` (EOPNOTSUPP) |
| Interop | `libc`, `libm`, `libpthread`, `libdl`, `libkernel*`... load as `dlopen(NULL)` (`pal/src/loader/module.cpp`) | A payload can't `dlopen` system libraries by name; the global handle finds their exports |
| Net | `net.inet.*.pcblist` loops stop on errors other than ENOMEM; missing `/etc/resolv.conf` (no `/etc` at all) is "no DNS info" | The sysctls don't exist (ENOENT looped forever); `DirectoryNotFoundException` wasn't caught |
| Names | `gethostname` → `$HOSTNAME` when empty | The console has no host name |
| Globalization | Static ICU; `pal_icushim_static.c` points ICU at `$ICU_DATA` and maps the archive | No ICU on the console |

Host defaults: `DOTNET_hostBuilder__reloadConfigOnChange=false`. FileSystemWatcher works now, but every watcher is a
polling thread, so config reload stays opt-in (`env.DOTNET_hostBuilder__reloadConfigOnChange=true`).

## Known gaps

Conformance (`samples/conformance`, run with `python port/deploy.py conf conformance` + `run`; `env.CONFORMANCE_ONLY=ipc`
picks groups, `env.CONFORMANCE_STACKS=1` prints full exceptions):
- **Active TCP listeners / connections** (`IPGlobalProperties`) throw: the kernel has no `net.inet.tcp.pcblist`.
- **Cross-process named `Mutex`**: the PAL's lock directory `$HOME/.dotnet/corefx/Runtime/SharedMemory/.dotnet` can't be
  opened right after it is created (ENOENT), although the same `mkdirat`/`openat`/`flock`/`mmap` sequence works in
  `native/probes/ipcprobe`. Not yet understood. Process-local synchronization is unaffected.
- **Unix domain sockets on `/data`**: EOPNOTSUPP. Bind them under `/system_tmp` (named pipes already go there).
- **`mkfifo`** is a broken stub (returns 45, errno 0).

Other:
- **Startup is slow:** about 7 s to start Kestrel and about 3.5 s for the first request, all JIT with a Checked
  runtime. Next steps: a Release runtime build, and ReadyToRun images compiled for freebsd-x64.
- **Intermittent `CreateCodeHeap` assert** (`heapSize >= initialRequestSize`) at startup, seen once in ~10 runs. Most
  likely the same intermittent EPERM when memory turns executable; a rerun works.
- **DNS** has no `/etc/hosts` or `/etc/resolv.conf`; only `localhost` was tested (conformance stays on loopback).
- **Kerberos/Negotiate** and serial ports are not built.
- **Unknown file-system type** shows as "unknown" in `DriveInfo`.
- **Debugging:** no debugger or `createdump`. Diagnose with PAL tracing (`env.PAL_DBG_CHANNELS`,
  `env.PAL_API_TRACING=stderr`) and probe apps like `samples/webprobe`. That probe interrupts a blocked request
  thread to get a stack trace.
