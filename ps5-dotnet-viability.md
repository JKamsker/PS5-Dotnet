# .NET 10 on PS5: viability check (M1 results)

**Date:** 2026-12-09 · **Console:** CFI-1216A, FW 13.60 (`kernel_get_fw_version` = `0x13600007`), jailbroken
(onionHEN + kstuff, Payload Manager 0.6.3) · **Toolchain:** ps5-payload-sdk v0.45 (same pin as PsPsPs5's agent)

Companion to `ps5-dotnet10-aspnetcore-plan.md`. That plan left the central question open: can a homebrew
process on this console run runtime-generated code? This file answers it with measurements from the console.

## Verdict

**Take the CoreCLR path, built against the PS5 payload SDK. Drop the Mono-interpreter fallback.**

JIT, the plan's decision gate, is **not** a problem. Every executable-memory method works in an ordinary
payload process **without raising privileges**, including the exact `shm_open(SHM_ANON)` double mapping that
CoreCLR's FreeBSD W^X code uses. The plan said to fall back to Mono only if JIT was denied, so that fallback is
no longer needed. NativeAOT stays useful only as a control experiment.

What is left is a normal (if sizeable) OS port. The findings below turn into a short list of PAL patches. One
real constraint remains: **a payload can map only about 2.1 GiB in total with no game running, and about 1.2 GiB while
a game runs**. It shares that pool with the home screen, so the GC and the runtime's reservations must be sized for it.

## Measured capabilities

Probes: `native/probes/capprobe.cpp`, `native/probes/ctxprobe.cpp`. Raw output: `native/probes/results/`.
Launched through Payload Manager (`loadpayload:/data/pldmgr/payloads/ps5dotnet/*.elf`); process authid
`0x480000001000000e`, uid 1, caps `00000000701c004000ff0000000000c0`.

| Area | Result | Matters for CoreCLR because |
|---|---|---|
| `mmap(RWX)`, `mmap(RW)`→`mprotect(RX/RWX)` | ✅ executes, back-patching works | JIT code heap, W^X off |
| `shm_open(SHM_ANON)` + RW view + RX view | ✅ | CoreCLR FreeBSD W^X double mapping (`minipal/Unix/doublemapping.cpp`), unchanged |
| `sceKernelJitCreateSharedMemory` + alias | ✅ | Console-native alternative |
| Same tests with all caps set / `kernel_mprotect` | ✅ (no difference) | No privilege escalation needed |
| Direct memory mapped RX | ❌ `0x80020016` | Irrelevant, other methods work |
| Threads, `thread_local`, 1.5 MiB stacks, `pthread_attr_get_np` | ✅ | Runtime threads, stack bounds |
| `pthread_kill(SIGRTMIN=65)` to a running thread | ✅ 5/5 delivered | GC suspension / activation injection |
| `sigaltstack`, `sigaction` SEGV/BUS/ILL | ✅ | Hardware exceptions, stack overflow |
| Editing the signal context and returning | ✅ **with corrected offsets** | NullReferenceException, hijacking |
| C++ throw/catch through 20 frames | ✅ | Native exception handling |
| `dl_iterate_phdr` | ❌ not in SDK libc | libunwind uses it to find `.eh_frame_hdr` |
| `dladdr`, `dlopen("libSceRandom.sprx")` | ✅ | Module lookup |
| Files (create/write/rename/stat/readdir/unlink/realpath) in `/data` | ✅ | `System.IO` |
| `CLOCK_MONOTONIC`, `usleep`, `arc4random_buf`, `/dev/urandom` | ✅ | Timers, entropy |
| TCP listen on LAN, `kqueue` readiness loop, AF_INET6, AF_UNIX, `pipe2` | ✅ (reports were fetched over LAN from this kqueue server) | Kestrel's BSD socket engine |
| `sysctl hw.physmem` / `hw.usermem` | ❌ returns 0 | GC memory-limit detection |
| `cpuset_getaffinity` | ❌ | Processor count (`sysconf` gives 16) |
| `sysctl kern.proc.pathname` | ❌ ENOENT | Own exe path (the host can pass it) |
| `environ` | empty | The host must set `DOTNET_*` itself |
| Page size | 16 KiB | Fine, the PAL queries it |

### Signal context layout (must patch)

The kernel delivers FreeBSD's `ucontext_t` shifted by **+0x30 bytes** compared with the SDK header:

| Field | SDK header offset | Actual offset |
|---|---|---|
| `mc_rdx` | 0x28 | 0x58 |
| `mc_rax` | 0x48 | 0x78 |
| `mc_rbx` | 0x50 | 0x80 |
| `mc_rip` | 0xB0 | 0xE0 |

Writes at the actual offsets take effect after the handler returns (RIP skip plus RAX set: PASS). With the SDK
header, CoreCLR would read garbage (`rip=6`) and its edits would be ignored. The probe loops forever on the fault,
which is how v1 hung. Before CoreCLR's `CONTEXTFromNativeContext` can be trusted, the remaining fields need
mapping: RSP/RBP/flags and especially the FPU/XSAVE area (`mc_fpstate`, `mc_xfpustate`).

### Address space and memory (the real constraint)

| Test | Result |
|---|---|
| Largest single `mmap` (PROT_NONE or RW) | 1216 MiB (game running; 2112 MiB without, see below) |
| Total of 512 MiB PROT_NONE reservations | 2 (1 GiB): reservations count fully |
| `sceKernelReserveVirtualRange` 16 GiB | ✅, but `MAP_FIXED` commits inside it still stop at 1 GiB |
| Touching 1 GiB | ✅ |
| `sceKernelGetDirectMemorySize` / flexible available | 12578 MiB / 8098 MiB (game running; direct = 0 without) |
| `RLIMIT_DATA` | 32 GiB (not the limiting factor) |

CoreCLR's defaults reserve far more than that: regions GC asks for 256 GiB. Required:
`GCHeapHardLimit` (start around 512 MiB) or an explicit `GCRegionRange`, and a modest executable-memory
reservation. An ASP.NET Core smoke app usually runs in 100–300 MiB, so this is enough for M5. It is not enough
for large apps.

**Where the ~1.2 GiB ceiling comes from: game running vs. closed (memprobe, 2026-12-09)**

The first runs (capprobe/ctxprobe) happened **while a game was running**. The user confirmed this; the klog
excerpt I had did not show the game's start, so my first reading ("no game") was wrong. `memprobe.cpp` was re-run
after the user closed the game. Both runs used the same spawn (`EXEC /system/vsh/app/NPXS40112/eboot.bin …
dmem#0 … category=unknown`), so the differences come from console state:

| Measurement | Game running | No game |
|---|---|---|
| Largest plain `mmap` (PROT_NONE, untouched) | 1216 MiB | **2112 MiB** |
| `sceKernelAvailableFlexibleMemorySize` | 8098 MiB | 8158 MiB |
| `sceKernelGetDirectMemorySize` | 12578 MiB | **0** (`AvailableDirectMemorySize` → `0x8002000c`) |
| Direct memory alloc + map RW | 2 MiB ✅ | ❌ `0x80020023` on the first 256 MiB chunk |

Reading:

- Payloads draw flexible memory from the **system pool** shared with SceShellUI (~640 MiB), SceShellCore and the
  daemons. That pool is about 2.1 GiB (`memory stats: total 138739` pages × 16 KiB). A running game takes ~900 MiB of
  the room a payload can map: the ceiling grew from 1.2 to 2.1 GiB once the game closed.
- While the game ran, holding 1 GiB pushed the pool to `free 1874` pages (~29 MiB): kernel `WARNING: LOW FMEM`.
  A .NET payload competes with the home screen; keep heaps ≲ 512 MiB and probes well under the ceiling.
- **Direct memory is only visible to the payload while a game runs.** Likely explanation (unproven): the payload's
  process inherits the current "big app" direct-memory budget, and without a big app it has none. So the game-side
  pool is **not** a way to get large heaps for a payload. It exists only when a game holds it.
- Ways to more memory: launch the host as a game-category homebrew app (eboot with a title id, like
  ProsperoEden/Lichii), which should get its own big-app budget. Untested; this would also mean no game runs at the
  same time.
- Payloads that `_exit(0)` leave on their own; ones that return from `main` linger (capprobe/ctxprobe had to be killed).

**Consistency and comparison with PS5LM (2026-12-09, no game):**

- Repeatable: four memprobe runs gave 2112, 2112, 2112 and 2176 MiB (64 MiB bisection steps).
- Not caused by how memory is requested: flexprobe holds 256 MiB steps with every page touched and stops at
  **2048 MiB with raw `mmap`, 2048 MiB with `malloc`, and 1792 MiB with `sceKernelMapFlexibleMemory`**.
  `sceKernelAvailableFlexibleMemorySize` stays at 8158 MiB throughout, so it doesn't show this limit.
- [PS5LM](https://github.com/cobanov/PS5LM) (`docs/CONSOLE.md`) measured a payload on FW 13.60 at **6.25 GiB malloc**
  (6 GiB in one block) out of the 8 GiB flexible pool, with no direct memory (the same `0x80020023`). Its
  explanation: elfldr runs `sys_budget_set(0)` before starting the payload, which gives it a system-app budget.
  Holding ~6 GiB froze the home screen.
- **Cause found: ShadowMount+.** It is not the launch path: the same probe sent straight to elfldr :9021 also
  stops at 2048/2048/1792 MiB. The kernel's FMEM table during the run showed `shadowmountplus.elf` (1.7beta12,
  up for days) with **4,411 MiB committed**, more than SceShellUI (3,763 MiB). ~4.9 GiB was swapped out, and the
  kernel logged `FMEM allocation timeout` / `LOW FMEM` with no game running. With ShadowMount+ stopped
  (user OK), **all three methods reached the 4 GiB cap** (`results/…_no-shadowmount.txt`). After the reload it
  used 24 MiB instead of the ~676 MiB (still growing ~1 MiB/min) it showed before, so it most likely leaks.
- Consequence: a .NET payload's memory depends on what other payloads hold. Long-running ShadowMount+ alone took
  ~2 GiB of headroom. A host should log the free pool at start. If the console is short, restart ShadowMount+
  (`loadpayload:repo/shadowmountplus@e8cce5d1` after `process_kill`).
- PS5LM also reports that payloads may only use **5 CPUs** (affinity mask `0xea00`: CPUs 9, 11, 13, 14, 15).
  Our `cpuset_getaffinity` returns `ERANGE`, so the PS5 kernel's cpuset size differs from the SDK header.
  .NET's `ProcessorCount` and thread pool must follow the real mask.
- More than ~6 GiB means a **native app** (title id + `param.json`): about 12 GiB of direct memory, but only about
  448 MiB of flexible memory, plain `mmap` fails in that sandbox, and `exit()` ends in SIGSYS. The GC and JIT would
  then have to live in direct memory: a bigger PAL change.

## Path decision

| Option | Verdict |
|---|---|
| **CoreCLR, FreeBSD port as base, cross-built with the SDK** (`prospero-cmake`, FreeBSD headers, libc++/libunwind) | **Go.** All gating facilities exist. Work is PAL/porting, not a security-model problem |
| Mono interpreter | Not needed. Fallback was conditional on JIT being denied |
| NativeAOT (control experiment) | Optional. Doesn't meet "replaceable managed assemblies" |
| Linux on PS5 + stock .NET | Not pursued: on 13.60 it would need the hypervisor exploit chain, and you'd lose the PS5 OS |

## Concrete porting list (feeds M2/M3)

1. **Build:** target the FreeBSD x64 configuration of `dotnet/runtime` at the tag the FreeBSD port uses. Cross-compile
   with the SDK's `toolchain/prospero.cmake`. Link CoreCLR, clrjit, `System.Native` and the host **statically
   into one payload ELF**, the singlefilehost model, to avoid relying on the SDK's `.so` loader early on.
   Build `System.Private.CoreLib` from the same commit.
2. **PAL `ucontext` mapping:** a PS5 variant of the `MCREG_*` macros (+0x30), plus FPU/XSAVE offsets, verified by an
   extended ctxprobe.
3. **`dl_iterate_phdr` shim:** single static ELF: one entry from the ELF's own program headers (`__ehdr_start`).
   Later also SDK-loaded modules.
4. **Memory:** set `GCHeapHardLimit`/`GCRegionRange` from the host. Optionally route `VirtualReserve` through
   `sceKernelReserveVirtualRange` so only commits count. Physical memory comes from the hard limit, because
   `hw.physmem` is 0.
5. **Small PAL fixes:** CPU count via `sysconf` (no `cpuset_getaffinity`). The host passes the exe/app paths and the
   `DOTNET_*` environment. Use `InvariantGlobalization=true` (no ICU) and HTTP only (no OpenSSL) for the first milestone.
6. **Launch:** Payload Manager `loadpayload` from `/data/pldmgr/payloads/ps5dotnet/`, app files in `/data/ps5dotnet/`.
   A long-lived payload process works: the probes ran minutes and served HTTP.

## Open questions (next probes)

- ~~Is the ~1.2 GiB limit per payload process?~~ Answered: shared system pool, ~1.2 GiB with a game running, ~2.1 GiB without.
- ~~Can direct memory back a big heap?~~ Not from a payload: there is none without a running game.
- Does a homebrew *app* launch (eboot + title id) get a big-app budget (flexible + direct)? Confirm the direct-memory
  link by re-running memprobe with a game running.
- Do file-backed `mmap`s of framework assemblies count against the system FMEM pool?
- Full `mcontext` field map including the FPU state, and `SA_SIGINFO` delivery on non-main threads during GC suspension.

## How to rerun

```bash
cd native/build-env && docker build -t ps5-dotnet-build .
cd ../probes && docker run --rm -v "$PWD:/src" ps5-dotnet-build make
# upload *.elf to /data/pldmgr/payloads/ps5dotnet/ (Web File Manager :8888), then:
curl -X POST -H 'X-PLDMGR-Request: 1' 'http://10.0.0.148:8084/loadpayload:/data/pldmgr/payloads/ps5dotnet/capprobe.elf'
curl http://10.0.0.148:5089/   # capprobe report (240 s); ctxprobe serves on :5090 (180 s)
```

Sources: probe runs above; ProsperoEden-Encore architecture notes (direct memory RW+RX aliases for its JIT):
https://github.com/niakw/ProsperoEden-Encore/blob/main/docs/PS5_NATIVE_ARCHITECTURE.md; Lichii PS5 port:
https://codeberg.org/mihawk/PS5_Lichii.
