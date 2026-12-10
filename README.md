<div align="center">

# PS5-Dotnet

**.NET 10 on a jailbroken PlayStation 5: CoreCLR with the JIT, ASP.NET Core, ReadyToRun, NativeAOT, plugins, Roslyn.**

![.NET 10.0.16](https://img.shields.io/badge/.NET-10.0.16-512BD4?logo=dotnet&logoColor=white)
![Runtime: CoreCLR + JIT](https://img.shields.io/badge/runtime-CoreCLR%20%2B%20JIT-blue)
![NativeAOT](https://img.shields.io/badge/NativeAOT-single%20ELF-blue)
![PS5 firmware 13.60](https://img.shields.io/badge/PS5%20firmware-13.60-003791?logo=playstation&logoColor=white)
![Status: research](https://img.shields.io/badge/status-research-orange)

</div>

Ordinary `dotnet publish` output runs on the PS5's own operating system (FreeBSD-based). There is no Linux VM and no
interpreter. The upstream `dotnet/runtime` is cross-compiled in its FreeBSD configuration with the
[ps5-payload-sdk](https://github.com/ps5-payload-dev/sdk), and the runtime, the JIT and the native libraries are
linked into one static payload ELF, **`ps5host`**. That ELF loads your app's IL from the console's disk. Or publish
with **NativeAOT**: then the app itself becomes one self-contained payload ELF.

```text
$ curl http://ps5:5000/
Hello from ASP.NET Core on .NET 10.0.16, running on a PS5 (FreeBSD 0.0-prototype r229358/releases/13.60 ...)
```

> [!WARNING]
> This is a research project for **jailbroken consoles only**. It needs a kernel exploit plus a payload loader (elfldr
> or Payload Manager). Nothing here contacts Sony or PSN, and the console needs no internet connection.

## Contents

- [What works](#what-works)
- [Performance](#performance)
- [Ways to publish](#ways-to-publish)
- [Quick start](#quick-start)
- [How it works](#how-it-works)
- [Repository layout](#repository-layout)
- [Known limitations](#known-limitations)
- [Documentation](#documentation)

## What works

[`samples/conformance`](samples/conformance) runs 160 checks on the console, from crypto to Blazor. All pass
except the active-TCP-listener list, which the kernel does not provide.

| Area | Status |
|---|---|
| Core runtime | ✅ JIT, GC, threads, async, exceptions; hardware faults become `NullReferenceException` |
| ASP.NET Core | ✅ Kestrel, minimal APIs, MVC, Razor Pages and views, Blazor (SSR + Server), SignalR, WebSockets, SSE, HTTP/2 |
| Plugins | ✅ `AssemblyLoadContext` + `AssemblyDependencyResolver`, collectible unload, v1 → v2 swap, `LoadFromStream` |
| Dynamic code | ✅ Roslyn compiling C# on the console, `Expression.Compile`, `DynamicMethod`, `AssemblyBuilder`, `dynamic` |
| Crypto / TLS | ✅ HTTPS, `SslStream` with TLS 1.3, RSA/ECDsa/AES (static OpenSSL 3.5) |
| Globalization | ✅ ICU cultures, collation, IDN (static ICU 77); IANA time zones |
| IO and IPC | ✅ Files, `FileSystemWatcher` (polling emulation), memory-mapped files, sockets, pipes, named `Mutex` |
| ReadyToRun | ✅ Framework, ASP.NET Core and apps precompiled for the PS5; Kestrel up in about 0.5 s |
| NativeAOT | ✅ One payload ELF per app, ASP.NET Core included; Kestrel up in 0.2 s ([docs](docs/nativeaot.md)) |
| Not available | ❌ Starting child processes, Kerberos/Negotiate, serial ports, the active-TCP-listener list |

## Performance

Release runtime on the console, which gives payloads 5 CPU cores. Full results are in
[`port/README.md`](port/README.md#results).

| | JIT only | With ReadyToRun | NativeAOT |
|---|---:|---:|---:|
| Launch → runtime initialized | 245 ms | 234 ms | – |
| Launch → Kestrel listening | 1.3 s | 0.54 s | **0.18–0.21 s** |
| First request from the LAN (cold) | 0.76 s | 0.24 s | **20–31 ms** |
| Kestrel `/json`, load test on the console itself | 49 000 req/s | **60 000 req/s** (p99 4.8 ms) | not measured |
| Kestrel over the LAN, 32 connections | ~7 300 req/s | ~7 300 req/s | ~6 900 req/s |

The LAN numbers are bound by the network round trip. The NativeAOT column is the `samples/web` app with server GC
([details](docs/nativeaot.md#tested-on-the-console)).

## Ways to publish

| Mode | What runs on the console | Startup | Dynamic code and plugins | Status |
|---|---|---|---|---|
| **JIT** (default) | `ps5host` + IL framework + your IL | ~1.3 s to Kestrel | ✅ all | ✅ |
| **ReadyToRun** | `ps5host` + precompiled framework + your precompiled app | ~0.5 s to Kestrel | ✅ all (the JIT stays available) | ✅ |
| **NativeAOT** | one self-contained ELF per app (2.8 MB hello, 28.5 MB ASP.NET Core) | ~0.2 s to Kestrel | ❌ no JIT: no plugins, no Roslyn | ✅ |

JIT and ReadyToRun share one host and one framework install on the console, so updating an app means uploading
only the app's own files. NativeAOT trades that for a single file with no JIT at run time, built from the same patched
runtime source ([docs/nativeaot.md](docs/nativeaot.md)).

## Quick start

<details>
<summary><b>Prerequisites</b></summary>

- A PS5 with a kernel exploit and a payload loader: elfldr (port 9021) or Payload Manager (port 8084). The PS5 Web
  File Manager payload is used for uploads.
- Docker (the build runs in a Linux container) and the .NET 10 SDK on the PC.
- Python 3 for `port/deploy.py`. Set `PS5_HOST` to the console's IP address.

</details>

```bash
# 1. Runtime source + PS5 patch
git clone --depth 1 --branch v10.0.16 https://github.com/dotnet/runtime port/runtime
git -C port/runtime -c core.autocrlf=false apply ../patches/dotnet-runtime-v10.0.16-ps5.patch

# 2. Build in the container (details and timings: port/README.md)
docker build -t ps5-dotnet-port port/build-env
port/dock.sh build-clr.sh && port/dock.sh build-managed.sh && port/dock.sh stage.sh && port/dock.sh stage-data.sh
port/dock.sh crossgen.sh                      # optional: ReadyToRun framework

# 3. Deploy the runtime once, then any app
export PS5_HOST=192.168.1.50
python port/deploy.py framework && python port/deploy.py aspnetcore && python port/deploy.py data
dotnet publish samples/web -c Release -o samples/web/out
python port/deploy.py app samples/web/out web
python port/deploy.py conf web aspnetcore=1
python port/deploy.py run 600                 # starts ps5host and streams its log

curl http://$PS5_HOST:5000/info
```

Your own app needs no changes. Publish it framework-dependent (`dotnet publish -c Release`), upload it with
`deploy.py app` and point the config at it with `deploy.py conf`.

<details>
<summary><b>The same app as NativeAOT</b> (no framework upload needed)</summary>

```bash
port/dock.sh build-aot.sh                     # once: NativeAOT runtime libraries and ILCompiler -> out/aot
port/publish-aot.sh samples/web web           # -> out/apps/web-aot/web.elf
python port/deploy.py aot out/apps/web-aot web
python port/deploy.py run-aot web 600
```

The app has to publish with `PublishAot=true` without trimming or AOT warnings. See
[docs/nativeaot.md](docs/nativeaot.md).

</details>

## How it works

```mermaid
flowchart LR
    subgraph PC
        A[dotnet publish] --> B[IL assemblies]
        B -. optional .-> C[crossgen2<br/>targetos freebsd]
        D[dotnet/runtime v10.0.16<br/>+ PS5 patch] --> E[ps5-payload-sdk clang<br/>in Docker]
        E --> F[ps5host.elf<br/>CoreCLR + JIT + System.Native<br/>+ OpenSSL + ICU]
        A -. NativeAOT .-> K[ILC + NativeAOT runtime<br/>linked with the SDK]
        K --> L[app.elf]
    end
    subgraph PS5
        G[Payload Manager / elfldr] --> H[ps5host]
        H --> I[framework<br/>/data/dotnet/shared]
        H --> J[your app<br/>/data/dotnet/apps/name]
    end
    B --> J
    C --> J
    F --> G
    L --> G
```

The patch teaches the FreeBSD runtime about the PS5. Each change has a measured reason; all of them are listed in
[`port/README.md`](port/README.md#what-the-patch-changes-and-why). Some examples:

- **Signals:** `ucontext` sits 0x30 bytes further on than on FreeBSD.
- **TLS:** thread-local storage is emulated.
- **CPUs:** payloads may use only 5 of the 16 cores.
- **Threads:** the default thread stack is 64 KiB, and `thread_local` destructors don't run at thread exit.
- **JIT memory:** the kernel sometimes refuses to make memory executable and accepts the same call a millisecond later.
- **libc:** the SDK's libc implements about 230 functions as raw syscall stubs that return error numbers as results.

## Repository layout

| Path | What |
|---|---|
| [`port/`](port/) | The CoreCLR port: patch, build scripts, `deploy.py`, ReadyToRun, test runners ([README](port/README.md)) |
| [`port/aot/`](port/aot/) | NativeAOT publish: linker wrapper, MSBuild hooks (with `build-aot.sh`, `publish-aot.sh`) |
| [`samples/hello`](samples/hello) | Console app: JIT, GC, exceptions, threads, IO, TCP |
| [`samples/web`](samples/web) | ASP.NET Core minimal API demo (`/`, `/info`, `/version`, `/fib/{n}`, `/echo`) |
| [`samples/conformance`](samples/conformance) | The 160-check suite that runs on the console |
| [`samples/plugins`](samples/plugins) | Plugin contract and sample plugins (NuGet dependency, resources, v1/v2, Roslyn) |
| [`samples/webprobe`](samples/webprobe) | Step-by-step ASP.NET startup probe for debugging |
| [`samples/aotprobe`](samples/aotprobe), [`samples/hostprobe`](samples/hostprobe) | NativeAOT probes: sleeps, timers, `Thread.Join`, GC suspension, host and Kestrel shutdown |
| [`tools/loadtest`](tools/loadtest) | Closed-loop HTTP load generator with latency percentiles |
| [`native/probes`](native/probes) | C++ capability probes for the console, with their raw results |
| [`docs/`](docs/) | Platform notes |

## Known limitations

- **Memory:** payloads share about 4–6 GiB with the system. The GC heap is capped (512 MiB by default,
  configurable).
- **Processes:** `Process.Start` can't spawn processes, and `Process.Threads` lists only the current thread.
- **Rest mode:** a console woken over the LAN goes back to rest after about 5 minutes unless someone uses the
  controller, and the payload stops with it.
- **Debugging:** breakpoints, stepping, variables and expression evaluation work for JIT apps, through netcoredbg
  on the PC over TCP ([docs/debugging.md](docs/debugging.md)). There are no dumps. A native crash is logged
  with registers and a stack you can symbolize.
- **Plugins:** code in collectible load contexts runs on the JIT, even from ReadyToRun images.
- **NativeAOT:** no JIT, so no plugins, Roslyn or `Reflection.Emit`; one ELF per app.

The full list is in [`port/README.md`](port/README.md#known-gaps).

## Documentation

| Document | Contents |
|---|---|
| [`port/README.md`](port/README.md) | Build, deploy, config keys, every runtime change and why, results, known gaps |
| [`docs/platform.md`](docs/platform.md) | Decisions and measured platform facts (signals, memory, CPUs, files, IPC, toolchain) |
| [`docs/nativeaot.md`](docs/nativeaot.md) | NativeAOT: usage, how it is built, runtime changes, results, limitations |
| [`ps5-dotnet-viability.md`](ps5-dotnet-viability.md) | Probe evidence with numbers |
| [`ps5-dotnet10-aspnetcore-plan.md`](ps5-dotnet10-aspnetcore-plan.md) | The original plan (milestones M0–M7) |
| [Issue #1](../../issues/1) | Roadmap and progress |
