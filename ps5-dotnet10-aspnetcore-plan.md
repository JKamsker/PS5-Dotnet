# .NET 10 + ASP.NET Core on PlayStation 5

**Engineering plan — 9 December 2026**  
**Target:** PS5 native user-space homebrew, x86-64, standard managed `net10.0` applications  
**Status:** Proposed port; no code has been deployed to or tested on your console.

## 1. Objective and definition of success

Run an ordinary ASP.NET Core 10 application under the PS5 operating system, without compiling the application to NativeAOT. Build and publish the app on a PC, transfer the managed output to the console, and execute it through a reusable native .NET host.

The initial target is an HTTP/1.1 Kestrel server accessible from a development computer on your private LAN. The eventual target includes MVC, normal reflection-based JSON serialization, dependency injection, runtime assembly loading, and ordinary application updates without rebuilding the host.

- [ ] A native PS5 homebrew host initializes a .NET 10 runtime and executes a normal console application's `Main`.
- [ ] The managed application's `.dll`, `.deps.json`, and `.runtimeconfig.json` come from an ordinary framework-dependent publish on a PC.
- [ ] The host resolves both `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` 10.0.x.
- [ ] Kestrel serves the smoke-test API from the PS5 itself; no PC-side web server or proxy supplies the response.
- [ ] Replacing the managed application with a second build changes the HTTP response without changing the native host or runtime hashes.
- [ ] A trusted, separately compiled managed assembly can be loaded at runtime and its methods invoked.
- [ ] The server survives concurrent requests, repeated starts/stops, and a sustained test without a crash or unbounded memory growth.

The .NET SDK, NuGet restore, and Roslyn compiler do **not** have to run on the console. An on-console SDK is a separate project. The installed PS5Upload Minion and ELF loader are existing development conveniences, not the .NET runtime itself.

## 2. Research baseline and runtime decision

| Starting point | Relevance | Status / caveat |
| --- | --- | --- |
| FreeBSD `lang/dotnet` | Primary CoreCLR and ASP.NET Core source-build reference | Community port, not a PS5 binary; FreshPorts lists 10.0.15 as of 1 Dec 2026, including a FreeBSD ASP.NET Core runtime pack. [1–3] |
| SharpProspero | Evidence that .NET 10 NativeAOT runtime components can be adapted to PS5 user space; native ABI and SDK reference | Does not provide a JIT or ordinary managed assembly execution. [4–6] |
| .NET runtime native host | Standard framework resolution, app launch, host APIs | Must be built/adapted for the actual target ABI. [7–9] |
| Modern Mono | Potential interpreter-based fallback for ordinary IL | .NET 10 ASP.NET Core compatibility on this custom target is unverified; runtime-generated-code behavior needs testing. [10] |
| PS4-OpenOrbis-Mono | Historical evidence of a managed homebrew workflow on a different console | Not a portable .NET 10 implementation. Do not copy console-specific binary modifications or proprietary components. [11] |
| PS5Upload / Minion | Transfer and manage your own development artifacts | Minion is the helper's browser UI; the PC client and Files features can manage files. It does not host .NET. [12–13] |

I did not find a publicly documented, directly usable PS5-native CoreCLR/.NET 10 ASP.NET Core runtime in the sources reviewed. This is not proof that no private or unpublished implementation exists.

### Primary path: CoreCLR based on the FreeBSD port

ASP.NET Core is a much broader target than a basic managed console application. CoreCLR is the best first choice for the desired compatibility with ordinary .NET server applications, assuming that the available user-space environment supports its runtime execution requirements. Reuse FreeBSD source changes, not its compiled binaries. The PS5's native module format, operating-system ABI, loader behavior, and runtime dependencies differ from FreeBSD.

### Fallback: Mono interpreter

If native runtime-generated code is not available through legitimate user-space facilities, evaluate the .NET 10 Mono interpreter. Build Mono and its matching CoreLib together, and run the same managed test suite. An interpreter does not automatically make every ASP.NET Core or `Reflection.Emit` feature work. Confirm the actual support instead of claiming compatibility from a Hello World test.

### Why not SharpProspero NativeAOT as the final solution?

It is useful as a control experiment for native runtime and basic networking behavior, but it does not meet the requirement for independently replaceable managed assemblies. ASP.NET Core's official NativeAOT support also excludes MVC and other dynamic features. [14–15]

### Decision gate

Continue with CoreCLR only if ordinary native loading, thread/runtime initialization, and supported execution of generated code are feasible in the chosen homebrew process. Otherwise switch to Mono, or record that the native-OS target is blocked. Do not change kernel security controls, patch firmware, or make security-policy bypasses dependencies of this runtime port. Linux on PS5 hardware with standard Linux .NET is a separate fallback if native PlayStation OS integration is not required.

## 3. Architecture

```mermaid
flowchart TD
    PC[Development PC: .NET 10 SDK] --> IL[Framework-dependent managed app publish]
    SRC[.NET runtime + FreeBSD source patches] --> PORT[PS5 native runtime port]
    PORT --> HOST[Reusable native homebrew host]
    IL --> APP[Managed app directory on PS5]
    HOST --> FXR[hostfxr / hostpolicy]
    FXR --> CLR[CoreCLR + matching CoreLib]
    CLR --> FX[NETCore.App + AspNetCore.App]
    APP --> FX
    FX --> K[Kestrel HTTP server]
    CLR --> PAL[PS5 user-space OS compatibility layer]
    K --> PAL
    CLIENT[Development PC: HTTP client] --> K
```

Keep three separately versioned outputs:

1. **Native host:** a normal PS5-compatible homebrew executable. It starts the runtime, passes arguments to managed `Main`, and reports startup failures.
2. **Runtime distribution:** matched native runtime components, managed framework assemblies and native dependencies. Built once per runtime revision/target.
3. **Application distribution:** ordinary IL assemblies, configuration and assets from PC-side `dotnet publish`. Updated independently.

Conceptual staging layout (relative paths, not a claim that these paths already exist on the PS5):

```text
ProsperoDotNet/
  host/                        # target-compatible homebrew executable
  dotnet/
    host/fxr/10.0.x/            # ported hostfxr native module
    shared/
      Microsoft.NETCore.App/10.0.x/
        System.Private.CoreLib.dll
        System.Runtime.dll
        ...                    # ported CoreCLR, hostpolicy, JIT, System.Native etc.
      Microsoft.AspNetCore.App/10.0.x/
        Microsoft.AspNetCore.Server.Kestrel.Core.dll
        ...                    # framework assemblies + required native components
  apps/
    SmokeWeb/
      SmokeWeb.dll
      SmokeWeb.deps.json
      SmokeWeb.runtimeconfig.json
      appsettings.json         # if used
  logs/
  manifest.json                # versions, source revisions, hashes
```

Native library names/extensions in this layout are intentionally unspecified until the target loader and host are working. Do not rename a Linux/FreeBSD `.so` to `.prx` and assume it works. Keep .NET logical library names and actual target module paths in a single documented mapping. The initial prototype may use a simplified runtime directory, but restore ordinary framework resolution before declaring success.

## 4. Development environment and repository

### PC and reference environment

- Linux x64 build workstation or WSL2 for native compilation; Windows is fine for ordinary C# builds.
- .NET 10 SDK, Git, CMake, Ninja, LLVM/Clang, Python, and normal native development tools.
- FreeBSD amd64 VM for a known-good reference implementation of the community .NET port.
- The source revision and user-space homebrew toolchain already compatible with your console. Record the version of the toolchain rather than assuming every SDK or firmware behaves identically.
- A dedicated working directory on the console, separate from system files, saved games, and PS5Upload itself.

Pin the .NET SDK, runtime source tag, FreeBSD ports revision, ASP.NET Core source/artifacts, native toolchain, and build dependencies in a manifest. `10.0.15` is a concrete reference version verified in the FreeBSD port, not a guarantee of the latest security release. Check current servicing availability when starting and keep the runtime and framework artifacts from a compatible, reproducible servicing build.

Suggested repository structure:

```text
prospero-dotnet/
  README.md
  versions.json
  upstream/                    # pinned upstream repositories or fetch manifest
  patches/                     # source-level changes, grouped by component
    host/
    coreclr/
    libraries-native/
  native/
    host/
    probes/
  managed/
    RuntimeSmoke/
    SmokeWeb/
    PluginProbe/
  scripts/
    build-reference/
    build-target/
    stage-artifacts/
    test-http/
  tests/
  docs/
    abi-matrix.md
    runbook.md
    compatibility.md
```

Keep patches small and independent of application code. Avoid bundling SDKs, copyrighted console binaries, development credentials, or unrelated console modifications. Preserve upstream license notices.

## 5. Milestone plan

| ID | Deliverable | Exit criterion | Rough effort* |
| --- | --- | --- | --- |
| M0 | Reference build + managed tests | Same ordinary DLL runs on PC and FreeBSD | 1–3 days |
| M1 | Target user-space capability matrix | Native homebrew probes give reproducible results | 2–5 days |
| M2 | Runtime native build and packaging | Target native artifacts build with no unexplained dependencies | 1–3 weeks |
| M3 | Runtime initialization | Managed `Main` runs; GC/exception/thread probes pass | 1–4 weeks |
| M4 | Framework and networking | Managed file and socket tests pass, async I/O works | 1–3 weeks |
| M5 | ASP.NET Core/Kestrel | Smoke API answers on PS5 over LAN | 3–10 days after M4 |
| M6 | Independent app/plugin updates + MVC | No native rebuild for ordinary app changes; MVC and assembly-load tests pass | 1–3 weeks |
| M7 | Stabilization and documentation | Repeated launches, soak tests, reproducible builds | Ongoing |

*Planning ranges for someone experienced with C++ runtime ports, not a promise or measured schedule. M2/M3 are feasibility gates and could take much longer or be impossible in a given process environment. The first useful milestone is M0, not uploading a full runtime blindly.

### M0 — Establish a normal .NET 10 baseline off-console

- [ ] Create the exact SmokeWeb project in Section 6 and a small console project `RuntimeSmoke`.
- [ ] Run the same managed publish on your PC and on an amd64 FreeBSD VM with the community runtime.
- [ ] Verify `dotnet --info` and `dotnet --list-runtimes` in both environments.
- [ ] On FreeBSD, confirm both `Microsoft.NETCore.App 10.0.x` and `Microsoft.AspNetCore.App 10.0.x` are actually installed. The existence of a runtime pack alone is not proof of an installed shared framework.
- [ ] Record assembly hashes and expected HTTP responses, GC behavior, exceptions, and process lifetime.
- [ ] Reproduce the upstream native hosting sample on the reference OS, then test running an ordinary app via the native host.

Reference VM setup: use the appropriate FreeBSD port/package instructions [1–3] and the pinned .NET runtime build documentation [16–17]. The port may differ between quarterly and main branches. Avoid assuming that a binary built for the VM is compatible with the PS5.

### M1 — Establish the supported native user-space environment

Use small, ordinary homebrew programs through the already available development environment. The goal is to measure compatibility, not alter system behavior.

| Capability | Expected evidence |
| --- | --- |
| Logging, process lifetime, arguments | Native app writes a unique marker, accepts a known configuration, exits cleanly |
| File access | Read a test file and create a log inside the development directory |
| Memory allocation and page-size reporting | Correct results using normal user-space APIs; reasonable memory availability |
| Native threads, mutexes, condition variables, TLS | Start and join a thread; synchronization and thread-local values work |
| Time / entropy | Monotonic clock advances and system entropy API succeeds |
| Module loading | A small target-built native library can be loaded and called through supported module APIs |
| Networking | Ordinary TCP loopback then LAN connection tests; no changes to system networking |
| Async I/O | Readiness notification and cancellation work using supported facilities |
| Runtime-generated code capability | Establish whether supported native runtime facilities are available; treat denial as a CoreCLR blocker |
| Exceptions and unwind | Native unwind/exception and thread cleanup tests work |

- [ ] Record firmware, console model, homebrew launch environment, SDK version, and available logging/cleanup mechanisms in `docs/abi-matrix.md`.
- [ ] Inspect available library/API declarations and compare them against the runtime's documented OS dependencies.
- [ ] Decide whether a normal long-lived homebrew application is supported. Prefer a dedicated process for the runtime; an ELF loader's payload context is not automatically equivalent to a full application process.
- [ ] Stop if the required runtime facilities are not supported. Use an interpreter fallback rather than attempting to bypass memory or process protections.

### M2 — Build the native runtime for the actual target

Use the community FreeBSD build as a source baseline. Port the OS-dependent layers to the available PS5 user-space APIs while retaining the upstream managed framework contract.

| Component | Porting focus |
| --- | --- |
| CoreCLR PAL (`src/coreclr/pal`) | Threads, timing, file I/O, synchronization, memory APIs, exception and unwind semantics |
| CoreCLR VM/JIT (`src/coreclr/vm`, `src/coreclr/jit`) | Correct x64 ABI and platform capabilities; do not rewrite the x64 JIT unnecessarily |
| Native host (`src/native/corehost`) | Application startup, path discovery, library loading and dependency resolution |
| Framework native shims (`src/native/libs`) | `System.Native`, filesystem and sockets, globalization, crypto, compression |
| Build/toolchain | Actual target ABI, C/C++ runtime, module format, TLS, link dependencies, unwind information |
| Shared frameworks | Matched .NET 10 managed libraries and ASP.NET Core framework assemblies |

- [ ] Establish a reproducible source-build of CoreCLR and native libraries for the reference FreeBSD VM before attempting a custom target.
- [ ] Review the FreeBSD ports patches and SharpProspero's runtime documentation for reusable source-level compatibility knowledge. NativeAOT's narrower dependency set is not proof that CoreCLR's larger dependency set is satisfied.
- [ ] Configure the target build and isolate compatibility adaptations in the smallest practical platform layer. Preserve real error codes; avoid fake-success stubs for required behavior.
- [ ] Build and inspect native outputs using normal toolchain inspection utilities on the PC. Validate architecture, dependencies, relocation/module format and unresolved symbol reports against the target toolchain.
- [ ] Build the matching CoreLib from the same runtime source/build. Do not mix CoreCLR with Mono or NativeAOT CoreLib binaries, or arbitrarily combine runtime servicing versions.
- [ ] Produce a manifest and staged artifact directory for testing, including symbol information where useful.

Do not assume `dotnet publish -r freebsd-x64` (or any invented `ps5-x64` RID) builds a PS5 port. A custom RID/targeting pack may be useful later for packaging, but ordinary portable IL app publishing does not need it in the first prototype.

### M3 — Bring up the reusable native host and execute IL

Prefer the upstream native hosting design [7–9] over inventing a new managed assembly loader. The intended flow, once the target-native modules exist, is:

```text
native entry -> validate local app path and runtime root
             -> initialize hostfxr for running an application
             -> resolve .runtimeconfig.json / .deps.json / shared frameworks
             -> start runtime + load matching CoreLib
             -> invoke managed Main with application arguments
             -> report exit status and clean up
```

For a framework-dependent application, the relevant standard APIs are `hostfxr_initialize_for_dotnet_command_line`, `hostfxr_run_app`, and `hostfxr_close`. The component-hosting delegate API is useful for a diagnostic library but not required for running a normal ASP.NET Core application's entry point. Record precise host errors at each boundary. An initial lower-level runtime bring-up is acceptable for diagnosis; the final host should honor normal framework/dependency resolution.

- [ ] Start `RuntimeSmoke.dll` with a known argument and verify output from managed `Main`.
- [ ] Verify runtime identity (`Environment.Version`, `RuntimeInformation.FrameworkDescription`, `RuntimeInformation.ProcessArchitecture`).
- [ ] Test object allocation, collection under memory pressure, generics, virtual dispatch, exception propagation, managed threads, `Task.Run`, timers, and `async`/`await`.
- [ ] Test loading a trusted local managed class library not present when the host was built.
- [ ] If a runtime operation fails, isolate it with a minimal test and fix the source-level compatibility layer; do not compensate with application rewrites that conceal the incompatibility.

Do not treat successful native host startup as success until the ordinary IL application actually executes. If choosing Mono, the equivalent requirement is to initialize the modern Mono runtime and its matching CoreLib and pass the same tests. See [10].

### M4 — Make the base class libraries and async sockets work

ASP.NET Core relies heavily on the base runtime libraries, especially native socket and event notification support. Test each independently before introducing Kestrel.

- [ ] `System.IO`: read, write, rename, enumerate and delete test files in the development directory.
- [ ] `System.Threading`: thread pool, tasks, timers, cancellation, concurrent collections.
- [ ] `System.Net.Sockets`: bind, listen, accept, send, receive, close; test both sync and async variants.
- [ ] `System.Net`: basic address handling and, later, DNS if required; do not assume DNS works just because loopback TCP works.
- [ ] Async readiness notification: multiple simultaneous connections, cancellation of pending accept/read, restart after close. Review BSD-specific socket implementation behavior, including the native event mechanism used by the selected runtime.
- [ ] Reflection, expression compilation, `System.Text.Json` reflection serialization, `AssemblyLoadContext` and loading assemblies from disk.
- [ ] Globalization, entropy/cryptography, compression, and TLS dependencies. For a minimal diagnostic build, document any temporary invariant-globalization setting; restore full features where the desired applications require them.

If synchronous networking works but async tasks hang, narrow the fault to the socket event engine, native notification adapter, or thread pool before touching Kestrel. Test native vs. managed behavior separately.

### M5 — Run the ordinary ASP.NET Core smoke application

- [ ] Install the **matching** `Microsoft.AspNetCore.App` framework in the staged runtime layout.
- [ ] Transfer the unchanged PC-published `SmokeWeb` directory, including its JSON metadata.
- [ ] Launch it through the reusable homebrew host using ordinary application configuration and explicit content root.
- [ ] Start with loopback HTTP; move to an explicit LAN address only once local behavior is correct and the development network is trusted.
- [ ] Confirm startup log, routing, reflection-based JSON output, DI service activation, and async endpoint behavior.
- [ ] Run the HTTP checks from Section 7 on the PC against the PS5.

Kestrel is the in-process HTTP server; neither IIS nor a desktop `dotnet` CLI is necessary. HTTP/1.1 is the first target. HTTPS, HTTP/2, HTTP/3, external authentication, and public exposure are explicitly deferred.

### M6 — Demonstrate real managed application compatibility

- [ ] Rebuild only `SmokeWeb.dll` with a new response version, transfer the app output, restart, and demonstrate the changed result with identical native artifact hashes.
- [ ] Create a separate class library, build normally, and load it with `AssemblyLoadContext` in a controlled local test; invoke a known method and check its result. Do not expose assembly upload or execution through HTTP.
- [ ] Run a conventional `dotnet new mvc -f net10.0` application, with its compiled views and content copied normally. Test controller discovery, model binding and view rendering.
- [ ] Test configuration sources, logging, background services, regular NuGet libraries and native P/Invoke dependencies only as needed.
- [ ] Record per-feature results: pass, fail, unsupported, or not tested. Mono in particular may differ in dynamic code features.

### M7 — Reliability and release

- [ ] 10 clean launch/stop cycles with no persistent changes outside the test directory.
- [ ] 100 successful sequential HTTP requests, followed by a bounded 10-client concurrency test from your own PC.
- [ ] A 30–60 minute LAN soak at modest load; record memory use, error count, latency and resource cleanup.
- [ ] Check that cancellation and graceful shutdown release sockets and that a subsequent launch can bind normally.
- [ ] Check available RAM and storage headroom before running larger applications; adjust GC configuration only on measured evidence.
- [ ] Rebuild the runtime from the recorded source/toolchain manifest and verify the resulting version/dependency manifest.
- [ ] Publish a compatibility report with exact tested firmware and launch environment. Track .NET 10 servicing updates and do not describe an experimental runtime as production ready.

## 6. First concrete deliverable — an ordinary ASP.NET Core application

On the PC with the .NET 10 SDK installed:

```bash
dotnet new web -n SmokeWeb -f net10.0
cd SmokeWeb
```

Replace `Program.cs` with:

```csharp
using System.Runtime.InteropServices;

var builder = WebApplication.CreateBuilder(args);
// Use the full standard host and reflection-based JSON behavior.
builder.Services.AddSingleton<BuildInfo>();

var app = builder.Build();

app.MapGet("/", () => "ASP.NET Core 10 smoke test");
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapGet("/runtime", (BuildInfo info) => Results.Ok(new
{
    version = info.Version,
    framework = RuntimeInformation.FrameworkDescription,
    architecture = RuntimeInformation.ProcessArchitecture.ToString(),
    runtimeVersion = Environment.Version.ToString()
}));
app.MapGet("/async", async (CancellationToken cancellationToken) =>
{
    await Task.Delay(20, cancellationToken);
    return Results.Ok(new { completed = true });
});
app.Run();

sealed class BuildInfo
{
    public string Version => "v1";
}
```

Publish a framework-dependent, non-AOT, non-trimmed application with no platform-specific apphost:

```bash
dotnet publish -c Release -f net10.0 --self-contained false \
  -p:UseAppHost=false -p:PublishAot=false -p:PublishTrimmed=false \
  -p:PublishReadyToRun=false -o ./publish
```

This produces normal managed application assemblies and dependency/runtime configuration files. It intentionally does not generate a native PS5 executable or bundle a Linux runtime.

Run the PC baseline:

```bash
dotnet ./publish/SmokeWeb.dll --urls http://127.0.0.1:5088
```

```bash
curl --fail http://127.0.0.1:5088/health
curl --fail http://127.0.0.1:5088/runtime
curl --fail http://127.0.0.1:5088/async
```

Expected responses (the actual runtime patch version may differ):

```json
{"status":"ok"}
{"version":"v1","framework":".NET 10.0.x","architecture":"X64","runtimeVersion":"10.0.x"}
{"completed":true}
```

Save the actual results rather than expecting the literal `x`. The build version proves that an independently published app changed; runtime identity alone does not prove that the correct native host was used. Keep hashes and on-console startup logs as additional evidence.

## 7. Deployment and verification using your existing PS5 setup

You said the console is on your LAN, with PS5Upload Minion and an ELF loader already available. Treat these as existing facilities; no new jailbreak or console security modifications are part of this project.

### Configuration to fill in locally

| Setting | Initial value |
| --- | --- |
| Console IP | Your console's actual private LAN IP, not yet supplied |
| Firmware | Record from console |
| PS5Upload version | Record from installed UI |
| Native development environment | Record toolchain and application/payload launch context |
| Artifact directory | A dedicated writable development folder confirmed in M1 |
| HTTP test port | `5088` (chosen to be distinct from PS5Upload's documented services; verify it is available) |
| App listen address | Loopback for initial tests; console's private LAN IP for the integration test |

### Manual test loop

1. Build on the PC and generate a manifest of artifact versions and SHA-256 hashes. Keep each runtime build in a distinct directory.
2. Transfer your own compiled application and supporting files with the existing PS5Upload file-transfer UI. Minion can be used to inspect and manage the staged files. Verify directory contents and transfer completion.
3. Use your existing authorized homebrew launch workflow to start the dedicated test host when it is available. The ELF loader can serve as an existing facility for short native development probes where its process model is suitable; it is not assumed to be a complete native application runtime.
4. Capture startup logs and verify that the native host starts the expected managed application. If startup fails, collect the first failing stage and return to the corresponding milestone.
5. From your PC, make HTTP requests to the new application's test port, not to the existing loader or PS5Upload management services.
6. Stop the test application using its normal shutdown path. Retain the logs and previous working staged artifacts to make rollback possible.

This plan deliberately does not automate remote payload execution or make the runtime dependent on modifications to the console's security boundaries. Build, stage and verify your own application artifacts, with an explicit human-controlled launch step.

### LAN HTTP checks (development PC)

Once Kestrel is running, replace `PS5_LAN_IP` below with the actual address. Bind the app to `http://PS5_LAN_IP:5088` through its normal `--urls` argument or configuration; see [18].

```bash
# Replace the placeholder before running.
BASE_URL='http://PS5_LAN_IP:5088'
curl --fail --max-time 5 "$BASE_URL/"
curl --fail --max-time 5 "$BASE_URL/health"
curl --fail --max-time 5 "$BASE_URL/runtime"
curl --fail --max-time 5 "$BASE_URL/async"
```

If these work, change the managed `BuildInfo.Version` to `v2`, republish only the app, transfer its new output, restart the host, and verify that `/runtime` returns `v2`. Do not rebuild or replace native runtime artifacts during this test.

Keep the console and development services on a trusted LAN. Do not port-forward them, publish the test application publicly, or make any runtime-management/assembly-loading endpoint accessible through HTTP. The smoke app is deliberately read-only and contains no credentials.

## 8. Failure triage

| First observed problem | Investigation / next step |
| --- | --- |
| Native host does not start | Recheck the target toolchain, native module format, supported launch context and normal dependency loading |
| Host cannot find framework | Check application metadata, explicit runtime root, path mapping and matched shared-framework versions |
| Runtime crashes before `Main` | Separate host/runtime initialization, CoreLib compatibility, thread initialization, GC and native dependencies |
| Runtime reports unsupported generated-code operation | Treat it as a decision-gate failure; evaluate Mono interpreter rather than bypassing platform protections |
| `DllNotFoundException` / `EntryPointNotFoundException` | Identify the logical native library and required export; check the target-built module and supported loader resolution |
| `PlatformNotSupportedException` | Isolate the API; determine whether the target runtime can implement it through documented/supported facilities |
| Works until GC or exception is triggered | Isolate GC/thread stack/unwind behavior with managed tests and normal native logs; do not introduce dummy success stubs |
| Socket bind fails | Check application lifecycle, selected address/port and allowed socket behavior |
| Sync sockets work, Kestrel hangs | Test asynchronous socket event notification, cancellation, timers and thread pool first |
| Kestrel starts but LAN requests time out | Verify app bind address, LAN isolation/firewall, and local loopback response |
| MVC or plugin loading fails | Test reflection and dynamic assembly loading separately, check framework feature coverage and matching artifacts |
| App works but repeatedly crashes under load | Measure resource exhaustion, cleanup, thread/GC behavior and native I/O error handling |

Keep one failure per issue, with a minimal reproducer, version manifest, expected result, actual result, and relevant logs. Do not retest a full ASP.NET app for every native fix when a smaller reproducer exists.

## 9. Immediate first work items

- [ ] Record the console firmware, actual PS5Upload version and existing native application launch context.
- [ ] Set up a .NET 10 PC baseline and publish `SmokeWeb` without AOT.
- [ ] Set up the FreeBSD VM reference; verify both shared frameworks and run the identical app there.
- [ ] Check out and pin the FreeBSD port and matching .NET runtime sources; review differences in the native build and PAL.
- [ ] Create the small native capability test suite and record results from the dedicated homebrew environment.
- [ ] Make a written CoreCLR-versus-Mono decision using M1 results. Do not commit to a large runtime build before this gate.
- [ ] Begin target runtime builds and host initialization tests; move to ASP.NET Core only after managed console and socket tests pass.

**Practical priority:** the first meaningful console achievement is a separately built, non-AOT `RuntimeSmoke.dll` executing `Main`. The first meaningful ASP.NET Core achievement is the unchanged `SmokeWeb.dll` answering a request directly on the PS5. Everything else should support those two milestones.

## 10. Sources and implementation references

Sources reviewed on 9 December 2026; prefer pinned release tags/commits while implementing. Main-branch links can evolve.

1. [FreeBSD Foundation — .NET port](https://freebsdfoundation.org/project/net-dotnet-port/)
2. [FreshPorts — lang/dotnet, versions and package manifest](https://dev.freshports.org/lang/dotnet/)
3. [FreeBSD ports tree — lang/dotnet source and patches](https://cgit.freebsd.org/ports/tree/lang/dotnet)
4. [SharpProspero — architecture](https://github.com/SvenGDK/SharpProspero/blob/main/docs/architecture.md)
5. [SharpProspero — runtime support](https://github.com/SvenGDK/SharpProspero/blob/main/runtime/README.md)
6. [SharpProspero — build pipeline](https://github.com/SvenGDK/SharpProspero/blob/main/docs/build-pipeline.md)
7. [Microsoft — Write a custom .NET runtime host](https://learn.microsoft.com/dotnet/core/tutorials/netcore-hosting)
8. [.NET runtime — native hosting design](https://github.com/dotnet/runtime/blob/main/docs/design/features/native-hosting.md)
9. [.NET runtime — hostfxr public API](https://github.com/dotnet/runtime/blob/main/src/native/corehost/hostfxr.h)
10. [.NET runtime repository — modern Mono runtime source](https://github.com/dotnet/runtime/tree/main/src/mono)
11. [PS4-OpenOrbis-Mono — historical PS4 example](https://github.com/marcussacana/PS4-OpenOrbis-Mono)
12. [PS5Upload — project and file transfer features](https://github.com/phantomptr/ps5upload)
13. [PS5Upload — Minion FAQ](https://github.com/phantomptr/ps5upload/blob/main/FAQ.md)
14. [Microsoft — NativeAOT deployment limitations](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/)
15. [Microsoft — ASP.NET Core 10 NativeAOT feature compatibility](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/native-aot?view=aspnetcore-10.0)
16. [.NET runtime — FreeBSD requirements](https://github.com/dotnet/runtime/blob/main/docs/workflow/requirements/freebsd-requirements.md)
17. [.NET runtime — cross-building CoreCLR](https://github.com/dotnet/runtime/blob/main/docs/workflow/building/coreclr/cross-building.md)
18. [Microsoft — Kestrel endpoint configuration](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/kestrel/endpoints?view=aspnetcore-10.0)

### Assumptions and outstanding unknowns

- The console firmware, exact PS5Upload version, target SDK, supported application launch context, memory budget and runtime-generated-code capability have not been established.
- Neither the FreeBSD port's binaries nor the .NET NativeAOT artifacts are assumed to be drop-in replacements for a PS5 CoreCLR build.
- The proposed host, runtime tree and smoke-test code have not been compiled or run for the PS5. The smoke-test example and commands are standard .NET usage, not evidence that the custom port works.
- CoreCLR is preferred over Mono for the broad ASP.NET Core compatibility goal; this is a design decision conditional on the capabilities measured in M1, not a claim that a JIT is currently supported on your console.
- The plan covers development and testing on your own console, not firmware changes, kernel modifications or exploitation.
