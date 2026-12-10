# Platform notes

The facts and decisions the port rests on, measured on a CFI-1216A with firmware 13.60 (onionHEN + kstuff,
Payload Manager). Probe details and raw numbers: [`ps5-dotnet-viability.md`](../ps5-dotnet-viability.md); every
runtime change: [`port/README.md`](../port/README.md#what-the-patch-changes-and-why).

## Decisions

1. **CoreCLR with the real JIT.** No Mono interpreter. JIT works in a plain payload. NativeAOT came later as an
additional way to publish, built from the same patched source ([nativeaot.md](nativeaot.md)).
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
| Files | `F_DUPFD_CLOEXEC` → EOPNOTSUPP; no inotify; `msync(MS_INVALIDATE)` → EBUSY | `dup` + `FD_CLOEXEC`; inotify emulated by polling; `msync` retried without `MS_INVALIDATE` |
| libc | The SDK's `libc.a` implements ~230 functions (`openat`, `mkdirat`, `readlink`, `statfs`, `futimens`, `mkfifo`, ...) as bare `syscall` stubs that ignore the carry flag: a failure returns the error number as the result, errno untouched (`openat` → "fd 2") | Both hosts link error-checking versions of the 22 the runtime and libraries call (`-Wl,--wrap`, `ps5syscalls.c`, list in `ps5syscalls.list`). Left alone: `umask` (cannot fail) and `posix_fadvise` (returns the error number by design) |
| libc | `fork` answers in two registers (rdx = 1 in the child); the SDK stub returns rax only, so the child also believed it was the parent | The `fork` wrapper reads rdx; `vfork` is implemented as `fork` (a C wrapper cannot be a real `vfork`) |
| Process | `execve` runs only signed programs; payload files fail `access(X_OK)` (EACCES) | `Process.Start` throws `Win32Exception` before it forks; starting another payload goes through the Payload Manager |
| libc | `clock_nanosleep` (syscall 244) returns ENOSYS at once, relative or absolute (`samples/aotprobe`); `nanosleep` works | NativeAOT `PalSleep` uses `nanosleep` against a monotonic deadline |
| TLS | `thread_local` destructors (libc++abi's emulated-TLS fallback) don't run at thread exit; pthread key destructors do | NativeAOT detects thread exit with a pthread key, as on Linux |
| IPC | AF_UNIX sockets bind on `/system_tmp` (tmpfs), not on `/data` (EOPNOTSUPP); no robust or process-shared pthread mutexes | Named pipes in `/system_tmp/dotnet-pipes` |
| Process | `KERN_PROC_PROC` works, `KERN_PROC_ALL`/`PATHNAME`/`INC_THREAD` don't; kernel `kinfo_proc` is 1096 bytes (SDK 1088); no `net.inet.*.pcblist` | Process info via `KERN_PROC_PROC`/`KERN_PROC_PID`, stride from `ki_structsize` |
| Environment | No `/tmp`, `/etc` (hosts, resolv.conf, localtime, ssl), `/usr/share/zoneinfo`, `HOME`, host name; `dlopen("libc…")` fails but `dlopen(NULL)` resolves libkernel exports | Host sets TMPDIR/HOME/TZDIR/TZ/LANG/SSL_CERT_FILE/ICU_DATA/HOSTNAME; data uploaded by `deploy.py data`; libc P/Invokes via `dlopen(NULL)` (PAL for CoreCLR, System.Native for NativeAOT, shared name list in `minipal/ps5.h`) |
| Files/net/time | `/data` FS ops, kqueue, TCP on LAN, IPv6/Unix sockets, monotonic clock, `/dev/urandom`: all OK | — |
| Toolchain | `-femulated-tls` (thread_local → `__emutls`), `-fno-plt`, PS-family 2-byte `wchar_t`, FreeBSD 11.4 libc | Avoid newer-FreeBSD APIs or shim them |
| Native title (later) | ~12 GiB direct + 448 MiB flexible; `mmap` fails in the sandbox; `exit()` → SIGSYS; some SDK stubs resolve to null (PS5LM `docs/CONSOLE.md`) | Separate host variant, if ever |

## Running things on the console

Launch a payload ELF either way:
- raw TCP to elfldr on port 9021 (send only complete ELFs there), or
- upload it below `/data/pldmgr/payloads/` and `POST :8084/loadpayload:<path>` (header `X-PLDMGR-Request: 1`) to
  Payload Manager. `port/deploy.py run` does this automatically when elfldr is not listening.

A console woken over the LAN (Remote Play wake packet) goes back to rest about 5 minutes later unless someone picks
up the controller; one turned on by hand stays on. Plan console work in such windows.
