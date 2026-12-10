"""Build, install and start a .NET project on the PS5 in one step: the entry point for IDE run configurations
(.vscode/tasks.json for VS Code, .run/ for Rider).

  python port/ide.py run <project folder, a folder inside it, or .csproj> [--aot] [--seconds N] [k=v ...]
      JIT (default): dotnet publish (framework-dependent IL), deploy.py install-app, deploy.py start: uploads only the
      app (the runtime is installed on the console), then streams the app's output until it exits or N seconds
      (default 3600) pass without output. Web SDK projects get the ASP.NET Core framework (aspnetcore=1).
      --aot: port/publish-aot.sh (NativeAOT, needs Git Bash and docker), deploy.py aot, deploy.py run-aot.
      k=v: config lines for the app, e.g. env.ASPNETCORE_URLS=http://0.0.0.0:5000 arg=--verbose
      --debug: Debug build, and the app waits before Main until a debugger attaches over TCP (port 4711, or
      --debug-port N); attach with the "PS5: attach" configurations (see docs/debugging.md).
  python port/ide.py adapter <project folder or .csproj> [--debug-port N]
      the debug adapter an IDE starts: netcoredbg (DAP on stdin/stdout) in the build container, attached to the app
      on the console, with the app's symbols from its local publish folder. Build it once with
      port/dock.sh debugger/build-dbi.sh and port/dock.sh debugger/build-netcoredbg.sh. PS5_FLAVOR=release when
      the console runs the Release host (the default host is Checked).
  python port/ide.py vs-launch <project folder or .csproj> [--debug-port N]
      write out/vs-debug-<name>.json for Visual Studio's Debug Adapter Host and print the Command Window line that
      attaches with it (start the app with run --debug first)
  python port/ide.py install-vscode
      install the "ps5-dotnet" debugger type into VS Code (tools/vscode-ps5-debug, copied to ~/.vscode/extensions)
  python port/ide.py stop
      stop the app started last (deploy.py kill)

The app name is the project's AssemblyName. PS5_HOST overrides the console address.
"""
import json
import os
import shutil
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
DEPLOY = [sys.executable, os.path.join(HERE, "deploy.py")]
DEFAULT_SECONDS = "3600"
DEFAULT_DEBUG_PORT = "4711"
HOST = os.environ.get("PS5_HOST", "10.0.0.148")
REMOTE_APPS = "/data/dotnet/apps"


def project_file(path):
    """The .csproj itself, or the one in the folder or its nearest parent (so an IDE can pass the open file's folder)."""
    if path.endswith(".csproj"):
        return os.path.abspath(path)
    folder = os.path.abspath(path)
    while True:
        projects = [f for f in os.listdir(folder) if f.endswith(".csproj")]
        if len(projects) == 1:
            return os.path.join(folder, projects[0])
        if projects:
            raise SystemExit(f"{folder}: more than one .csproj ({', '.join(projects)}); pass the .csproj")
        parent = os.path.dirname(folder)
        if parent == folder or folder == ROOT:
            raise SystemExit(f"{path}: no .csproj in it or above it")
        folder = parent


def project_properties(proj):
    out = subprocess.run(["dotnet", "msbuild", proj, "-getProperty:AssemblyName", "-getProperty:UsingMicrosoftNETSdkWeb"],
                         capture_output=True, text=True, check=True).stdout
    props = json.loads(out)["Properties"]
    return props["AssemblyName"], props.get("UsingMicrosoftNETSdkWeb", "").lower() == "true"


def step(*cmd):
    print(f"[ide] {' '.join(cmd[1:] if cmd[0] == sys.executable else cmd)}", flush=True)
    result = subprocess.run(list(cmd), env={**os.environ, "MSYS_NO_PATHCONV": "1"})
    if result.returncode != 0:
        raise SystemExit(result.returncode)


def parse(args):
    """Flags (--aot, --debug, --seconds N, --debug-port N) and the remaining arguments."""
    flags = {"aot": False, "debug": False, "seconds": DEFAULT_SECONDS, "port": DEFAULT_DEBUG_PORT}
    rest = []
    it = iter(args)
    for a in it:
        if a in ("--aot", "--debug"):
            flags[a[2:]] = True
        elif a == "--seconds":
            flags["seconds"] = next(it, DEFAULT_SECONDS)
        elif a == "--debug-port":
            flags["port"] = next(it, DEFAULT_DEBUG_PORT)
        else:
            rest.append(a)
    if not rest:
        raise SystemExit(__doc__)
    if not flags["port"].isdigit():
        raise SystemExit(f"--debug-port {flags['port']}: not a port number")
    return flags, rest


def publish_dir(name):
    return os.path.join(ROOT, "out", "apps", name)


def run(args):
    flags, rest = parse(args)
    aot, seconds = flags["aot"], flags["seconds"]
    proj, pairs = project_file(rest[0]), rest[1:]
    name, web = project_properties(proj)
    if aot and flags["debug"]:
        raise SystemExit("--debug needs the JIT runtime: NativeAOT apps have no managed debugger support")
    if aot:
        step("bash", os.path.join(HERE, "publish-aot.sh"), os.path.dirname(proj), name)
        step(*DEPLOY, "aot", os.path.join(ROOT, "out", "apps", f"{name}-aot"), name, *pairs)
        step(*DEPLOY, "run-aot", name, seconds)
        return
    out = publish_dir(name)
    config = "Debug" if flags["debug"] else "Release"
    step("dotnet", "publish", proj, "-c", config, "-o", out, "-p:UseAppHost=false", "--nologo", "-v", "q")
    if flags["debug"]:
        # Not authenticated: anyone on the network can debug (and so run code in) the app while it listens.
        pairs = [f"env.DOTNET_DbgTransportListen=0.0.0.0:{flags['port']}", "env.DOTNET_DbgTransportWait=1", *pairs]
    step(*DEPLOY, "install-app", out, name, *(["aspnetcore=1"] if web else []), *pairs)
    step(*DEPLOY, "start", name, seconds)


def adapter(args):
    """Run netcoredbg in the build container with stdin/stdout passed through: the IDE talks DAP to it."""
    flags, rest = parse(args)
    name, _ = project_properties(project_file(rest[0]))
    app = publish_dir(name)
    if not os.path.isdir(app):
        raise SystemExit(f"{app}: not published yet (python port/ide.py run {rest[0]} --debug)")
    logs = os.path.join(ROOT, "out", "debugger-logs")  # writable: e.g. ide.py adapter <project> --log=/logs/ncdb.log
    os.makedirs(logs, exist_ok=True)
    mount = lambda local, inside, mode="ro": ["-v", f"{local}:{inside}:{mode}"]
    # The debugger libraries must match the console runtime's flavor (its log says "flavor=...").
    flavor = os.environ.get("PS5_FLAVOR", "checked").lower()
    cmd = ["docker", "run", "-i", "--rm", "-e", f"PS5_FLAVOR={flavor}", "-v", "ps5-dotnet-work:/work",
           *mount(HERE, "/src"), *mount(os.path.join(ROOT, "out"), "/out"), *mount(app, "/app"),
           *mount(logs, "/logs", "rw"),
           "ps5-dotnet-port", "bash", "/src/debugger/ps5dbg.sh",
           f"{HOST}:{flags['port']}", f"{REMOTE_APPS}/{name}", *rest[1:]]
    # No output of our own: stdout is the protocol stream.
    raise SystemExit(subprocess.run(cmd, env={**os.environ, "MSYS_NO_PATHCONV": "1"}).returncode)


# Any id: the console's runtime is found through the TCP transport. Above Linux's pid_max, so it never names a process
# on the machine running netcoredbg (same value as tools/vscode-ps5-debug/extension.js).
REMOTE_PROCESS_ID = 99999999


def vs_launch(args):
    """Launch file for Visual Studio's Debug Adapter Host (DebugAdapterHost.Launch in the Command Window)."""
    flags, rest = parse(args)
    proj = project_file(rest[0])
    name, _ = project_properties(proj)
    launch = {
        "name": f"PS5: {name}",
        "type": "coreclr",
        "request": "attach",
        "processId": REMOTE_PROCESS_ID,
        "justMyCode": True,
        "$adapter": sys.executable,
        "$adapterArgs": f'"{os.path.join(HERE, "ide.py")}" adapter "{proj}" --debug-port {flags["port"]}',
    }
    path = os.path.join(ROOT, "out", f"vs-debug-{name}.json")
    with open(path, "w", encoding="utf-8") as f:
        json.dump(launch, f, indent=2)
    print(f"[ide] wrote {path}. In Visual Studio: View > Other Windows > Command Window, then:")
    print(f'DebugAdapterHost.Launch /LaunchJson:"{path}"')


def install_vscode():
    source = os.path.join(ROOT, "tools", "vscode-ps5-debug")
    version = json.load(open(os.path.join(source, "package.json"), encoding="utf-8"))["version"]
    target = os.path.join(os.path.expanduser("~"), ".vscode", "extensions", f"ps5-dotnet.ps5-dotnet-debug-{version}")
    shutil.rmtree(target, ignore_errors=True)
    shutil.copytree(source, target)
    print(f"[ide] installed {target}; reload VS Code (Developer: Reload Window)")


def main(argv):
    if not argv:
        raise SystemExit(__doc__)
    if argv[0] == "run":
        return run(argv[1:])
    if argv[0] == "adapter":
        return adapter(argv[1:])
    if argv[0] == "vs-launch":
        return vs_launch(argv[1:])
    if argv[0] == "install-vscode":
        return install_vscode()
    if argv[0] == "stop":
        return step(*DEPLOY, "kill")
    raise SystemExit(__doc__)


if __name__ == "__main__":
    main(sys.argv[1:])
