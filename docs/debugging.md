# Running and debugging from the IDE

What exists today: starting apps from the IDE, the diagnostic tools over TCP, and a managed debugger for JIT apps
(see "Debugger" below).

| | JIT (`ps5host`) | NativeAOT |
|---|---|---|
| Start from VS Code / Rider, output in the IDE | yes (`port/ide.py`) | yes (`port/ide.py --aot`) |
| Traces, counters, managed stacks, GC dumps (`dotnet-trace`, `dotnet-counters`, `dotnet-stack`, `dotnet-gcdump`) | yes, over TCP (`DOTNET_DiagnosticPorts` + `dotnet-dsrouter`) | yes, same way (`EventSourceSupport`) |
| Native crash report (signal, registers, symbolized frames) | yes (host crash reporter) | yes |
| Breakpoints, stepping, variables | yes: netcoredbg over TCP (below) | no: native only, with gdb (below) |

## Start an app from the IDE

`port/ide.py run <project>` builds the project, installs it on the console and starts it. The output streams into
the IDE's terminal until the app exits. Only the app is uploaded, because the runtime is installed on the console
(see "Installed apps" in [port/README.md](../port/README.md#installed-apps-and-launchers)). Set `PS5_HOST` to the
console's address.

- **VS Code:**
  - `Terminal → Run Task → PS5: run (JIT)` runs the project of the file open in the editor.
  - `PS5: run (NativeAOT)` publishes it with NativeAOT instead.
  - `PS5: run project...` lets you pick a sample.
  - `PS5: stop` ends the app.
  - The tasks are in [.vscode/tasks.json](../.vscode/tasks.json).
- **Rider:** the run configurations in [.run/](../.run) (`PS5 run web`, `PS5 run web (NativeAOT)`, `PS5 stop`).
  Copy one and change the project path for your own app.
- **Command line:** `python port/ide.py run samples/web` (add `--aot` for NativeAOT, `k=v` for config lines such as
  `env.ASPNETCORE_URLS=http://0.0.0.0:5000`); `python port/ide.py stop`.

Stopping the task in the IDE only stops the log stream. Use `PS5: stop` to end the app.

## Diagnostics over TCP

The diagnostic server (EventPipe) is built with its TCP transport on the PS5, as on Android and iOS: the tools run on
the PC, and a payload's `TMPDIR` cannot always hold the Unix socket the other platforms use. It is off unless the
app's config names a port. The port has no authentication, so open it only on a network you trust.

```bash
# 1. The app listens on the console (config line, e.g. through ide.py or deploy.py install-app):
python port/ide.py run samples/web "env.DOTNET_DiagnosticPorts=0.0.0.0:9000,listen,nosuspend"

# 2. On the PC: dotnet-dsrouter connects to the console and offers a local diagnostic port to the tools
dotnet tool install -g dotnet-dsrouter dotnet-trace dotnet-counters dotnet-stack dotnet-gcdump
dotnet-dsrouter server-client -ipcs ps5-diag -tcpc <ps5-ip>:9000

# 3. Any of the tools, through the router
dotnet-counters monitor --diagnostic-port ps5-diag,connect
dotnet-trace collect --diagnostic-port ps5-diag,connect --profile cpu-sampling
dotnet-stack report --diagnostic-port ps5-diag,connect
dotnet-gcdump collect --diagnostic-port ps5-diag,connect
```

Use `suspend` instead of `nosuspend` to hold the app before `Main` until a tool connects, for example to trace
startup. `dotnet-dump` does not work: it needs `createdump`, a separate process, and the console only runs signed
programs.

## Debugger

**Status, tested on the console with `samples/hello` through the adapter's DAP interface:**
- attach, a breakpoint in a method, the stack, locals, stepping and continuing;
- expression evaluation, including calls that run in the app (`System.Environment.ProcessorCount + 1`,
  `name.ToUpper()`);
- detaching, after which the app runs to its end.

The IDE front ends (VS Code, Visual Studio, Rider) still have to be tried with it.

The managed debugger is CoreCLR's own, split across two machines:

- **Console (debuggee):** the debugger code is already in `ps5host`. Normally it talks to a local debugger through a
  pair of FIFOs. On the PS5 it listens on a TCP port instead (`DOTNET_DbgTransportListen=[address:]port`; the code is
  in `debug/inc/twowaypipe.h`). With `DOTNET_DbgTransportWait=1` the app waits before `Main` until a debugger has
  connected, so breakpoints in startup code bind. Memory reads and writes go over the same connection; no `ptrace`.
- **PC (debugger):** [netcoredbg](https://github.com/Samsung/netcoredbg) (MIT, speaks DAP) loads `mscordbi` and the
  DAC built for a PS5 target. They run on Linux: in the `ps5-dotnet-port` container, started for each session.
  - On connect, the debugger sends a short hello, and the console answers with its runtime's base address and the
    address of its DAC table. Its executable is stripped and static, so the debugger cannot look these up. The console
    drops connections that don't start with the hello within 10 s and keeps waiting, so a port scan or a browser
    doesn't break the session. TCP keepalive notices a debugger PC that went away without closing (about 1 minute).
  - In this mode, `mscordbi` never opens, reads or kills a local process by the console's pid.

**The port is not authenticated.** While an app listens, anyone on the network can debug it, which means running code
in it. Only `--debug` turns it on; use it on a network you trust.

### One-time setup

```bash
port/dock.sh debugger/build-dbi.sh        # mscordbi + DAC for PS5 targets, Linux x64 -> out/debugger/checked/
port/dock.sh debugger/build-netcoredbg.sh # netcoredbg 3.2.0 + port/debugger/netcoredbg-ps5.patch -> out/debugger/netcoredbg/
```

**The debugger libraries must match the console runtime's flavor.** A Checked runtime (the default `ps5host.elf`) has
extra fields in its data structures, so a Release DAC reads them at the wrong offsets: the first symptom is a crash
in netcoredbg right after the attach. The host's log names its flavor (`ps5host: start ... flavor=checked`). For the
Release host, build with `FLAVOR=Release port/dock.sh debugger/build-dbi.sh` (to `out/debugger/release/`) and set
`PS5_FLAVOR=release` where the adapter starts.

Both run in the build container. The second downloads the netcoredbg sources and a .NET SDK (for netcoredbg's own
managed part) into the build volume on its first run. Rebuild the DBI whenever you rebuild `ps5host`: the DAC must
match the runtime build.

### Debug from the IDE

`python port/ide.py run <project> --debug` publishes a Debug build, installs it, and starts it with the debugger port
(4711; `--debug-port N` changes it). Then attach with `python port/ide.py adapter <project>`, the debug adapter. It
runs netcoredbg in the container, passes DAP through stdin/stdout, and maps the app's folder on the console to its
local publish folder for symbols. Breakpoints match the source paths in the PDB without regard to case or `\` vs `/`,
so paths from a Windows build work.

- **VS Code:**
  - Run `python port/ide.py install-vscode` once. It installs the small `ps5-dotnet` debugger type from
    [tools/vscode-ps5-debug](../tools/vscode-ps5-debug), then reload the window.
  - Pick **PS5: debug (project of the open file)** and press F5. It runs the `PS5: run for debugging` task, attaches
    once the app's log says the debugger transport is listening, and stops the app afterwards.
  - The configurations are in [.vscode/launch.json](../.vscode/launch.json).
- **Visual Studio 2022:**
  - Start the app with `--debug`.
  - `python port/ide.py vs-launch <project>` writes a launch file and prints a line for the Command Window
    (`View → Other Windows → Command Window`), for example
    `DebugAdapterHost.Launch /LaunchJson:"...\out\vs-debug-web.json"`.
  - Visual Studio then debugs through the same adapter.
  - Ctrl+F5 without debugging uses the `PS5 (JIT)` profile in the samples' `launchSettings.json`.
- **Rider:**
  - Rider can't use another .NET debugger engine. Its run configurations in [.run/](../.run) and the
    `launchSettings.json` profiles start apps.
  - To try breakpoints: the [LSP4IJ](https://github.com/redhat-developer/lsp4ij) plugin has a generic DAP client.
    Add a *Debug Adapter Protocol* run configuration with the command `python port/ide.py adapter <project>` and the
    parameters `{"request": "attach", "processId": 99999999}`. This is untested.

Limits:
- **After a debugger crashes or is killed without detaching, restart the app.** The runtime keeps the session for
  that debugger and rejects new ones (upstream behaviour). A clean detach (stopping the debug session) is fine.
- JIT apps only. NativeAOT apps have no managed debugger: use gdb, as below.
- Framework assemblies have no symbols on the PC, so "just my code" (the default) steps over them.
- Hot reload and edit-and-continue are untested.

### Diagnosing the adapter

`python port/ide.py adapter <project> --log=/logs/netcoredbg.log` passes the option on to netcoredbg, which then logs
to `out/debugger-logs/`; in an IDE configuration, add it to the adapter's arguments. With `NCDB_GDB=1` set in the
container, `port/debugger/ps5dbg.sh` runs netcoredbg under gdb and writes gdb's output to `out/debugger-logs/gdb.txt`;
gdb is not in the image, so install it first. The debug info for `mscordbi` and the DAC is next to them
(`out/debugger/<flavor>/*.dbg`); gdb finds it. `NCDB_GDB_SCRIPT=/logs/<file>` runs a gdb script first (breakpoints, a
`catch signal SIGSEGV` with commands).

### NativeAOT

Native debugging with gdb against a gdb server payload ([gdbsrv](https://github.com/ps5-payload-dev/gdbsrv)), using
the unstripped ELF from `out/apps/<name>-aot-symbols/`. Not set up yet.

Until the debugger is proven on the console, use the crash reporter, PAL tracing (`env.PAL_DBG_CHANNELS`) and the
diagnostic tools above (`dotnet-stack` shows where every managed thread is).
