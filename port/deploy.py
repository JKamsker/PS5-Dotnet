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

Uploads go through the Web File Manager payload (:8888, client in wfm.py), which it loads via Payload Manager and
stops again. PS5_HOST overrides the console address (default 10.0.0.148).
"""
import json
import os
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
PID_FILE = os.path.join(ROOT, "out", "ps5host.pid")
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


def cmd_conf(name, *pairs):
    suffix = "-r2r" if "r2r=1" in pairs else ""
    framework = f"{REMOTE_ROOT}/shared{suffix}"
    if "aspnetcore=1" in pairs:
        framework += f":{REMOTE_ROOT}/aspnetcore{suffix}"
    pairs = tuple(p for p in pairs if p not in ("aspnetcore=1", "r2r=1"))
    lines = [f"app={REMOTE_ROOT}/apps/{name}/{name}.dll", f"framework={framework}",
             f"log_listen={LOG_PORT}", "log_wait_s=20", f"log_file={REMOTE_ROOT}/logs/ps5host.log"]
    lines += list(pairs)
    write_remote_text(f"{REMOTE_ROOT}/ps5host.conf", "\n".join(lines) + "\n")
    # Read on top of ps5host.conf by the Release host only: its CoreLib must match the Release runtime.
    write_remote_text(f"{REMOTE_ROOT}/ps5host.release.conf", f"framework={REMOTE_ROOT}/release{suffix}:{framework}\n")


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


def cmd_run(seconds="120"):
    launch(os.path.join(ROOT, "out", ELF_NAME))
    deadline = time.time() + 30
    while True:
        try:
            log = socket.create_connection((HOST, LOG_PORT), timeout=5)
            break
        except OSError:
            if time.time() > deadline:
                raise SystemExit("ps5host did not open its log port")
            time.sleep(0.3)
    log.settimeout(float(seconds))
    pending = ""
    try:
        while True:
            chunk = log.recv(65536)
            if not chunk:
                break
            text = chunk.decode(errors="replace")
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
    if cmd == "run":
        return cmd_run(*args)
    if cmd == "kill":
        return cmd_kill(*args)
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
        else:
            raise SystemExit(__doc__)
    finally:
        wfm_stop()


if __name__ == "__main__":
    main(sys.argv[1:])
