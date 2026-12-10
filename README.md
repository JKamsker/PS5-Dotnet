# PS5-Dotnet: .NET 10 (CoreCLR) on a jailbroken PS5

Goal: run ordinary, framework-dependent .NET 10 apps (first a console app, then ASP.NET Core/Kestrel) on the
PS5's own OS, not NativeAOT and not Linux. Console: CFI-1216A, FW 13.60, onionHEN + kstuff, Payload Manager.

**Status (2026-12-10): working.** Console apps and ASP.NET Core apps run on the PS5 under CoreCLR with the JIT, on
a Checked or a Release runtime. On Release the runtime is up 245 ms after launch and Kestrel listens after 1.3 s;
Kestrel serves ~49 000 req/s on the console (loopback, p99 6 ms) and ~7 400 req/s to a PC over the LAN, where the
network round trip is the limit. 157 of 159 conformance checks pass on the console: TLS/HTTPS (static OpenSSL), full
globalization (static ICU), time zones, FileSystemWatcher, plugins loaded with `AssemblyLoadContext` and
`AssemblyDependencyResolver` (unload, swap, Roslyn compiling C# on the console), dynamic code (`Expression.Compile`,
`DynamicMethod`, `AssemblyBuilder`), MVC, Razor, Blazor Server, SignalR and WebSockets. Apps are updated by
replacing only their own files. How to build and run it, the results, the list of runtime changes and the known gaps
are in `port/README.md`.

| File | What |
|---|---|
| `README.md` | This brief: the facts and decisions the port rests on |
| `ps5-dotnet-viability.md` | Evidence: every probe result, with numbers |
| `ps5-dotnet10-aspnetcore-plan.md` | The original plan (milestones M0–M7). Partly superseded by this brief |
| `native/build-env/` | Docker build image: ps5-payload-sdk v0.45 (sha-pinned) |
| `native/probes/` | Capability probes (C++ payloads) and their raw results |
| `port/` | The CoreCLR port itself (see `port/README.md`) |
| `samples/hello`, `samples/web`, `samples/webprobe` | Console test app, ASP.NET Core demo, step-by-step ASP.NET probe |
| `samples/conformance` | 159 checks run on the console: platform (crypto, TLS, ICU, time zones, IO, FSW, MMF, sockets, IPC, interop...), plugins, dynamic code, ASP.NET Core (MVC, Razor, Blazor, SignalR, WebSockets), stress, perf |
| `samples/plugins` | Plugin contract, sample plugins (NuGet dependency, satellite resources, v1/v2, Roslyn) for the conformance plugin checks |
| `tools/loadtest` | Closed-loop HTTP load generator with latency percentiles |

## Decisions

1. **CoreCLR with the real JIT.** No Mono interpreter, no NativeAOT. JIT works in a plain payload.
2. **Run as a payload first** (elfldr / Payload Manager), not as a native title. ASP.NET Core fits in the payload
   memory budget. A title host (12 GiB of direct memory) is a later option for big-memory workloads. It needs the
   GC on direct memory and a different sandbox (see below).
3. **Build:** upstream `dotnet/runtime` release/10.0 in its **FreeBSD** configuration, cross-compiled with the
   SDK's compiler (`x86_64-sie-ps5` target, SDK sysroot = FreeBSD 11.4 headers + PS5 libc).
4. **One static ELF:** coreclr, clrjit, System.Native and the host linked into a single payload (singlefilehost
   model). No dependency on the SDK's `.so` loader at first.
5. **Managed side unchanged:** IL from an ordinary `dotnet publish` on the PC. `System.Private.CoreLib` and the
   framework are built from the same runtime commit for `freebsd-x64`.

## Platform facts the port must handle (measured on the console)

| Area | Fact | Port consequence |
|---|---|---|
| JIT | RWX `mmap`, `mprotect`, `shm_open(SHM_ANON)` double mapping all work, no extra privileges | W^X double mapping unchanged |
| Signals | `ucontext` = FreeBSD layout **+0x30 bytes** (RIP 0xE0, RAX 0x78); edits at the right offsets take effect | PAL `MCREG_*` macros for PS5; map the FPU/XSAVE fields too |
| Signals | `SIGRTMIN` (65) via `pthread_kill` is delivered; `sigaltstack` works | Activation injection OK |
| Unwind | SDK has no `dl_iterate_phdr` | Shim using the ELF's own program headers |
| Memory | Payloads share the system flexible pool (~8 GiB) with the OS; ~4–6 GiB usable. **ShadowMount+ leaks** (4.4 GiB after days; restart it). With a game running, less. No direct memory for payloads | Cap the GC (`GCHeapHardLimit`, `GCRegionRange`); GC default reserve of 256 GiB fails |
| Memory | Page size 16 KiB; `hw.physmem` sysctl returns 0 | Physical memory from config/limit |
| CPUs | `sysconf` = 16, but payloads may only run on **5 CPUs** (mask `0xea00`, per PS5LM); `cpuset_getaffinity` → `ERANGE` with the SDK's `cpuset_t` | Fix the cpuset size; `ProcessorCount` = real mask |
| Process | `kern.proc.pathname` and `KERN_PROC_PID` fail; `environ` empty; stdin may be closed; `exit` from `main` lingers, `_exit` works | Host passes paths/env, reopens fds 0–2, exits with `_exit` |
| Threads | Default pthread stack is **64 KiB** (main thread 2 MiB); bounds via `pthread_attr_get_np` are correct | Runtime default stack 1.5 MiB |
| Files | `F_DUPFD_CLOEXEC` → EOPNOTSUPP; no inotify; `futimens`/`utimensat`/`posix_fallocate`/`mkfifo` are broken stubs (garbage return, errno 0); `msync(MS_INVALIDATE)` → EBUSY | `dup` + `FD_CLOEXEC`; inotify emulated by polling; `futimes`; `msync` retried without `MS_INVALIDATE` |
| IPC | AF_UNIX sockets bind on `/system_tmp` (tmpfs), not on `/data` (EOPNOTSUPP); no robust or process-shared pthread mutexes | Named pipes in `/system_tmp/dotnet-pipes` |
| Process | `KERN_PROC_PROC` works, `KERN_PROC_ALL`/`PATHNAME`/`INC_THREAD` don't; kernel `kinfo_proc` is 1096 bytes (SDK 1088); no `net.inet.*.pcblist` | Process info via `KERN_PROC_PROC`/`KERN_PROC_PID`, stride from `ki_structsize` |
| Environment | No `/tmp`, `/etc` (hosts, resolv.conf, localtime, ssl), `/usr/share/zoneinfo`, `HOME`, host name; `dlopen("libc…")` fails but `dlopen(NULL)` resolves libkernel exports | Host sets TMPDIR/HOME/TZDIR/TZ/LANG/SSL_CERT_FILE/ICU_DATA/HOSTNAME; data uploaded by `deploy.py data`; libc P/Invokes via `dlopen(NULL)` |
| Files/net/time | `/data` FS ops, kqueue, TCP on LAN, IPv6/Unix sockets, monotonic clock, `/dev/urandom`: all OK | — |
| Toolchain | `-femulated-tls` (thread_local → `__emutls`), `-fno-plt`, PS-family 2-byte `wchar_t`, FreeBSD 11.4 libc | Avoid newer-FreeBSD APIs or shim them |
| Native title (later) | ~12 GiB direct + 448 MiB flexible; `mmap` fails in the sandbox; `exit()` → SIGSYS; some SDK stubs resolve to null (PS5LM `docs/CONSOLE.md`) | Separate host variant, if ever |

## Running things on the console

Build: `docker build -t ps5-dotnet-build native/build-env`. Launch our own ELF either way:
- raw TCP to elfldr `10.0.0.148:9021` (allowed for our own complete ELFs only; never send anything to :9048), or
- upload to `/data/pldmgr/payloads/ps5dotnet/` and `POST :8084/loadpayload:<path>` (header `X-PLDMGR-Request: 1`).

Wake/rest with PsPsPs5's `psp5 ps5 wake|rest`. Log every console change in `AI-Workspaces/PS5/README.md`.
