"""Deploy the .NET runtime files and an app to the PS5, and run ps5host.

Usage (from Git Bash: prefix with MSYS_NO_PATHCONV=1):
  python port/deploy.py framework                 upload out/dotnet/shared -> /data/dotnet/shared (skips files already current on the console)
  python port/deploy.py aspnetcore                upload out/dotnet/aspnetcore -> /data/dotnet/aspnetcore
  python port/deploy.py data                      upload tzdata, CA bundle and ICU data (zoneinfo/, ssl/, icu/; see stage-data.sh)
  python port/deploy.py release                   upload the Release CoreLib (out/dotnet/release -> /data/dotnet/release)
  python port/deploy.py r2r                       upload the ReadyToRun builds from crossgen.sh (out/dotnet/*-r2r ->
                                                  /data/dotnet/shared-r2r, aspnetcore-r2r, release-r2r)
  python port/deploy.py app <dir> <name>          upload an app folder -> /data/dotnet/apps/<name> (top-level files always;
                                                  subfolders such as plugins/ only when changed)
  python port/deploy.py conf <name> [k=v ...]     write /data/dotnet/ps5host.conf for app <name>, and ps5host.release.conf
                                                  (Release CoreLib first); aspnetcore=1 adds the ASP.NET Core folder,
                                                  r2r=1 uses the ReadyToRun folders instead of the IL ones
  python port/deploy.py ls <remote dir>            list a folder on the console
  python port/deploy.py run [seconds]             start the host and stream its log: out/ps5host.elf, or with
                                                  FLAVOR=release out/ps5host-release.elf. Sent to elfldr :9021; if
                                                  elfldr is not running, uploaded to the Payload Manager folder and
                                                  started with loadpayload.
  python port/deploy.py kill [pid]                stop ps5host via the Payload Manager (default: pid of the last run)
  python port/deploy.py aot <dir> <name> [k=v ...] NativeAOT app from port/publish-aot.sh: its files (except the ELF)
                                                  -> /data/dotnet/aot/<name>, config <name>.conf there (k=v lines
                                                  added, e.g. env.RUN_SECONDS=60)
  python port/deploy.py run-aot <name> [seconds]  start out/apps/<name>-aot/<name>.elf and stream its log, like
                                                  run (Payload Manager folder: <name>.elf)

Installed runtime (the framework is installed once; apps are started by name, without sending the runtime):
  python port/deploy.py install-app <dir> <name> [k=v ...]
                                                  upload the app (like app), write its own config
                                                  /data/dotnet/apps/<name>/<name>.conf (k=v as for conf), make sure the
                                                  host ELF on the console is current, and install a launcher payload
                                                  /data/pldmgr/payloads/dotnet-apps/<name>.elf (port/launcher; build it
                                                  with port/dock.sh launcher/build.sh). The Payload Manager lists it:
                                                  the app starts from the console's menu, no PC needed.
  python port/deploy.py start <name> [seconds]   start an installed app through its launcher and stream its log
  python port/deploy.py apps                     list the installed launchers

Uploads go through the Web File Manager payload (:8888, client in wfm.py), which it loads via Payload Manager and
stops again. PS5_HOST overrides the console address (default 10.0.0.148).
"""
import codecs
import hashlib
import json
import os
import re
import socket
import sys
import time
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
sys.path.insert(0, HERE)
from wfm import Wfm  # noqa: E402

# App output is UTF-8 (culture names, symbols); the Windows console code page cannot print all of it.
sys.stdout.reconfigure(encoding="utf-8", errors="replace")

HOST = os.environ.get("PS5_HOST", "10.0.0.148")
WFM = Wfm(HOST)
WFM_ELF = "/data/pldmgr/payloads/ps5-web-file-manager/ps5-web-file-manager_v1.12.elf"
REMOTE_ROOT = "/data/dotnet"
LOG_PORT = 5100
PLDMGR_DIR = "/data/pldmgr/payloads/ps5dotnet"  # Payload Manager only starts ELFs below /data/pldmgr/payloads
FLAVOR = os.environ.get("FLAVOR", "checked").lower()
ELF_NAME = "ps5host.elf" if FLAVOR == "checked" else f"ps5host-{FLAVOR}.elf"
FORCE = os.environ.get("DEPLOY_FORCE") == "1"  # re-upload every file
UPLOAD_ATTEMPTS = 4
APPS_PLDMGR_DIR = "/data/pldmgr/payloads/dotnet-apps"  # one launcher per installed app
LAUNCHER_ELF = os.path.join(ROOT, "out", "launcher.elf")
LAUNCH_MARKER = b"PS5DOTNET-LAUNCH:"  # must match port/launcher/launcher.c
LAUNCH_AREA = 1024
PID_FILE = os.path.join(ROOT, "out", "ps5host.pid")
HOST_UPLOADS = os.path.join(ROOT, "out", "host-uploads.json")  # hash of each host ELF last uploaded, per console
NAME_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]*$")  # same rule as port/publish-aot.sh
PID_PREFIX = "ps5host: start pid="


def pldmgr_load(path):
    req = urllib.request.Request(f"http://{HOST}:8084/loadpayload:{path}", data=b"", method="POST",
                                 headers={"X-PLDMGR-Request": "1"})
    return urllib.request.urlopen(req, timeout=20).read().decode(errors="replace")


def wfm_up():
    try:
        WFM.list("/data")
        return True
    except Exception:
        return False


def wfm_start():
    if wfm_up():
        return
    pldmgr_load(WFM_ELF)
    for _ in range(30):
        time.sleep(1)
        if wfm_up():
            return
    raise SystemExit("Web File Manager did not come up")


def wfm_stop():
    try:
        urllib.request.urlopen(urllib.request.Request(f"http://{HOST}:8888/api/exit", data=b"", method="POST"),
                               timeout=10).read()
    except Exception:
        pass


def remote_listing(path):
    try:
        entries = WFM.list(path)
    except Exception:
        return None
    result = {}
    for e in entries or []:
        if isinstance(e, dict) and "name" in e:
            result[e["name"]] = (e.get("size", -1), e.get("mtime", 0))
    return result


def is_current(local_path, remote):
    """The console copy is current if it has the same size and was written after the local file changed."""
    if remote is None:
        return False
    size, mtime = remote
    return size == os.path.getsize(local_path) and mtime >= int(os.path.getmtime(local_path))


def put_with_retry(local_path, remote_dir, attempts=UPLOAD_ATTEMPTS):
    for attempt in range(1, attempts + 1):
        try:
            WFM.put(local_path, remote_dir)
            return
        except Exception as e:  # the file manager drops connections now and then, mostly on big files
            if attempt == attempts:
                raise
            print(f"  retry {attempt}/{attempts - 1} for {os.path.basename(local_path)}: {e}")
            time.sleep(2 * attempt)
            wfm_start()  # the file manager may have exited; reload it through the Payload Manager


def ensure_dir(path):
    parent, name = path.rstrip("/").rsplit("/", 1)
    if remote_listing(path) is None:
        if parent and remote_listing(parent) is None:
            ensure_dir(parent)
        WFM.mkdir(parent or "/", name)


def upload_dir(local_dir, remote_dir, force=False, force_subdirs=None):
    """force: re-send files even if current; force_subdirs (default: force) applies to subfolders."""
    if force_subdirs is None:
        force_subdirs = force
    ensure_dir(remote_dir)
    existing = remote_listing(remote_dir) or {}
    names = sorted(os.listdir(local_dir))
    sent = 0
    for n in names:
        p = os.path.join(local_dir, n)
        if os.path.isdir(p):
            upload_dir(p, f"{remote_dir}/{n}", force_subdirs)
            continue
        if not (force or FORCE) and is_current(p, existing.get(n)):
            continue
        put_with_retry(p, remote_dir)
        sent += 1
    print(f"{remote_dir}: {sent} uploaded, {len(names) - sent} unchanged")


def write_remote_text(remote_path, text):
    tmp = os.path.join(ROOT, "out", os.path.basename(remote_path))
    with open(tmp, "w", newline="\n") as f:
        f.write(text)
    put_with_retry(tmp, remote_path.rsplit("/", 1)[0])
    print(f"{tmp} -> {remote_path} ({len(text)}B)")


def host_config(name, pairs, log_wait_s, log_file):
    """ps5host config text for app <name>, and the Release overlay (its CoreLib must match the Release runtime)."""
    suffix = "-r2r" if "r2r=1" in pairs else ""
    framework = f"{REMOTE_ROOT}/shared{suffix}"
    if "aspnetcore=1" in pairs:
        framework += f":{REMOTE_ROOT}/aspnetcore{suffix}"
    pairs = tuple(p for p in pairs if p not in ("aspnetcore=1", "r2r=1"))
    lines = [f"app={REMOTE_ROOT}/apps/{name}/{name}.dll", f"framework={framework}",
             f"log_listen={LOG_PORT}", f"log_wait_s={log_wait_s}", f"log_file={log_file}"]
    lines += list(pairs)
    return "\n".join(lines) + "\n", f"framework={REMOTE_ROOT}/release{suffix}:{framework}\n"


def cmd_conf(name, *pairs):
    text, release = host_config(name, pairs, 20, f"{REMOTE_ROOT}/logs/ps5host.log")
    write_remote_text(f"{REMOTE_ROOT}/ps5host.conf", text)
    write_remote_text(f"{REMOTE_ROOT}/ps5host.release.conf", release)


def ensure_host_installed():
    """Uploads the host ELF to the Payload Manager folder unless this PC uploaded the same bytes there before.

    Size and time are not enough here: rebuilds often keep the size (page padding), and the console's clock may run
    ahead of the PC's, and every installed app would keep starting a stale host."""
    local = os.path.join(ROOT, "out", ELF_NAME)
    if not os.path.exists(local):
        raise SystemExit(f"out/{ELF_NAME} missing: build the host first (port/dock.sh stage.sh)")
    digest = hashlib.sha256(open(local, "rb").read()).hexdigest()
    uploads = json.load(open(HOST_UPLOADS)) if os.path.exists(HOST_UPLOADS) else {}
    key = f"{HOST}:{PLDMGR_DIR}/{ELF_NAME}"
    ensure_dir(PLDMGR_DIR)
    on_console = (remote_listing(PLDMGR_DIR) or {}).get(ELF_NAME)
    if FORCE or uploads.get(key) != digest or on_console is None or on_console[0] != os.path.getsize(local):
        put_with_retry(local, PLDMGR_DIR)
        uploads[key] = digest
        with open(HOST_UPLOADS, "w") as f:
            json.dump(uploads, f, indent=1)
        print(f"installed {ELF_NAME} in {PLDMGR_DIR}")
    return f"{PLDMGR_DIR}/{ELF_NAME}"


def make_launcher(name, config_path, host_path):
    """A copy of out/launcher.elf that names this app's config and the host (see port/launcher/launcher.c)."""
    if not os.path.exists(LAUNCHER_ELF):
        raise SystemExit("out/launcher.elf missing: build it with port/dock.sh launcher/build.sh")
    elf = bytearray(open(LAUNCHER_ELF, "rb").read())
    at = elf.find(LAUNCH_MARKER)
    if at < 0 or elf.find(LAUNCH_MARKER, at + 1) >= 0:
        raise SystemExit("out/launcher.elf: launch marker not found exactly once")
    payload = f"{config_path}\n{host_path}".encode() + b"\0"
    room = LAUNCH_AREA - len(LAUNCH_MARKER)
    if len(payload) > room:
        raise SystemExit(f"launcher paths too long ({len(payload)} > {room} bytes)")
    start = at + len(LAUNCH_MARKER)
    elf[start:start + room] = payload.ljust(room, b"\0")
    path = os.path.join(ROOT, "out", "launchers", f"{name}.elf")
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "wb") as f:
        f.write(elf)
    return path


def cmd_install_app(local_dir, name, *pairs):
    remote = f"{REMOTE_ROOT}/apps/{name}"
    upload_dir(local_dir, remote, force=True, force_subdirs=False)
    # Short log wait: started from the console's menu, nobody connects, and the log goes to the file.
    text, release = host_config(name, pairs, 5, f"{REMOTE_ROOT}/logs/{name}.log")
    write_remote_text(f"{remote}/{name}.conf", text)
    write_remote_text(f"{remote}/{name}.release.conf", release)
    host = ensure_host_installed()
    launcher = make_launcher(name, f"{remote}/{name}.conf", host)
    ensure_dir(APPS_PLDMGR_DIR)
    put_with_retry(launcher, APPS_PLDMGR_DIR)
    print(f"installed {name}: launcher {APPS_PLDMGR_DIR}/{name}.elf -> {host}")


def validate_name(name):
    """App names become remote paths and part of the launcher's HTTP request: plain ASCII only."""
    if not NAME_RE.match(name):
        raise SystemExit(f"invalid app name {name!r}: letters, digits, '.', '_' and '-' only")


def cmd_aot(local_dir, name, *pairs):
    remote = f"{REMOTE_ROOT}/aot/{name}"
    ensure_dir(remote)
    existing = remote_listing(remote) or {}
    for n in sorted(os.listdir(local_dir)):
        p = os.path.join(local_dir, n)
        if os.path.isdir(p):
            upload_dir(p, f"{remote}/{n}")
        elif not n.endswith(".elf") and (FORCE or not is_current(p, existing.get(n))):
            put_with_retry(p, remote)
    # The app reads this path (baked in by port/aot/publish.sh); the keys are ps5host's.
    lines = [f"log_listen={LOG_PORT}", "log_wait_s=20", f"log_file={REMOTE_ROOT}/logs/{name}-aot.log"]
    write_remote_text(f"{remote}/{name}.conf", "\n".join(lines + list(pairs)) + "\n")


def launch(elf_path):
    """Sends the ELF to elfldr :9021; if nothing listens there, starts it through the Payload Manager instead."""
    elf = open(elf_path, "rb").read()
    name = os.path.basename(elf_path)
    try:
        s = socket.create_connection((HOST, 9021), timeout=10)
    except OSError as e:
        print(f"elfldr :9021 not reachable ({e}); starting {name} through the Payload Manager")
        wfm_start()
        try:
            ensure_dir(PLDMGR_DIR)
            existing = (remote_listing(PLDMGR_DIR) or {}).get(name)
            if FORCE or not is_current(elf_path, existing):
                put_with_retry(elf_path, PLDMGR_DIR)
                print(f"uploaded {name} to {PLDMGR_DIR}")
        finally:
            wfm_stop()
        print(pldmgr_load(f"{PLDMGR_DIR}/{name}").strip())
        return
    s.sendall(elf)
    s.close()
    print(f"sent {name} ({len(elf)} bytes) to elfldr")


def cmd_run(seconds="120", elf_path=os.path.join(ROOT, "out", ELF_NAME)):
    launch(elf_path)
    stream_log(seconds)


def cmd_start(name, seconds="120"):
    print(pldmgr_load(f"{APPS_PLDMGR_DIR}/{name}.elf").strip())
    stream_log(seconds, hint="if the launcher failed, the console shows why in a notification; "
                             "is the app installed (deploy.py apps)?")


def stream_log(seconds, hint=None):
    deadline = time.time() + 30
    while True:
        try:
            log = socket.create_connection((HOST, LOG_PORT), timeout=5)
            break
        except OSError:
            if time.time() > deadline:
                raise SystemExit("ps5host did not open its log port" + (f" ({hint})" if hint else ""))
            time.sleep(0.3)
    decoder = codecs.getincrementaldecoder("utf-8")(errors="replace")  # chunks may split a UTF-8 sequence
    log.settimeout(float(seconds))
    pending = ""
    try:
        while True:
            chunk = log.recv(65536)
            if not chunk:
                break
            text = decoder.decode(chunk)
            if pending is not None:
                pending += text
                if PID_PREFIX in pending and "\n" in pending.split(PID_PREFIX, 1)[1]:
                    pid = pending.split(PID_PREFIX, 1)[1].split()[0]
                    with open(PID_FILE, "w") as f:
                        f.write(pid)
                    pending = None
            sys.stdout.write(text)
            sys.stdout.flush()
    except socket.timeout:
        print(f"\n[deploy] no more output after {seconds} s")
    print("[deploy] log closed")


def cmd_kill(pid=None):
    if pid is None:
        if not os.path.exists(PID_FILE):
            raise SystemExit("no pid given and no out/ps5host.pid from a previous run")
        pid = open(PID_FILE).read().strip()
    req = urllib.request.Request(f"http://{HOST}:8084/process_kill?pid={int(pid)}", data=b"", method="POST",
                                 headers={"X-PLDMGR-Request": "1"})
    print(f"kill {pid}: {urllib.request.urlopen(req, timeout=20).read().decode(errors='replace')}")
    if os.path.exists(PID_FILE):
        os.remove(PID_FILE)


def main(argv):
    if not argv:
        raise SystemExit(__doc__)
    cmd, args = argv[0], argv[1:]
    # The commands' app-name argument (position in args), validated before it becomes a path anywhere.
    name_at = {"conf": 0, "start": 0, "run-aot": 0, "app": 1, "aot": 1, "install-app": 1}.get(cmd)
    if name_at is not None:
        if len(args) <= name_at:
            raise SystemExit(__doc__)
        validate_name(args[name_at])
    if cmd == "run":
        return cmd_run(*args)
    if cmd == "kill":
        return cmd_kill(*args)
    if cmd == "start":
        return cmd_start(*args)
    if cmd == "run-aot":
        return cmd_run(*args[1:2], elf_path=os.path.join(ROOT, "out", "apps", f"{args[0]}-aot", f"{args[0]}.elf"))
    wfm_start()
    try:
        if cmd == "framework":
            upload_dir(os.path.join(ROOT, "out", "dotnet", "shared"), f"{REMOTE_ROOT}/shared")
        elif cmd == "ls":
            for name, size in sorted((remote_listing(args[0]) or {}).items()):
                print(f"{size:>12}  {name}")
        elif cmd == "data":
            for sub in ("zoneinfo", "ssl", "icu"):
                local = os.path.join(ROOT, "out", "dotnet", sub)
                if os.path.isdir(local):
                    upload_dir(local, f"{REMOTE_ROOT}/{sub}")
        elif cmd == "aspnetcore":
            upload_dir(os.path.join(ROOT, "out", "dotnet", "aspnetcore"), f"{REMOTE_ROOT}/aspnetcore")
        elif cmd == "release":
            upload_dir(os.path.join(ROOT, "out", "dotnet", "release"), f"{REMOTE_ROOT}/release")
        elif cmd == "r2r":
            for sub in ("shared-r2r", "aspnetcore-r2r", "release-r2r"):
                upload_dir(os.path.join(ROOT, "out", "dotnet", sub), f"{REMOTE_ROOT}/{sub}")
        elif cmd == "app":
            # Top-level files always (small; same-size rebuilds are common); plugins/ etc. only when changed.
            upload_dir(args[0], f"{REMOTE_ROOT}/apps/{args[1]}", force=True, force_subdirs=False)
        elif cmd == "conf":
            cmd_conf(*args)
        elif cmd == "aot":
            cmd_aot(*args)
        elif cmd == "install-app":
            cmd_install_app(*args)
        elif cmd == "apps":
            for name in sorted(remote_listing(APPS_PLDMGR_DIR) or {}):
                print(name[:-4] if name.endswith(".elf") else name)
        else:
            raise SystemExit(__doc__)
    finally:
        wfm_stop()


if __name__ == "__main__":
    main(sys.argv[1:])
