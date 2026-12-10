"""Soak test: samples/web on the console under repeated LAN load for a long time, with memory and GC samples.

  python port/soak.py <minutes> [jit|aot] [--load S] [--pause S] [--conns N]

Before: JIT  python port/deploy.py install-app samples/web/out web aspnetcore=1 env.Logging__LogLevel__Default=Warning
        AOT  port/publish-aot.sh samples/web web; python port/deploy.py aot out/apps/web-aot web
             env.Logging__LogLevel__Default=Warning
Each round runs tools/loadtest for --load seconds (default 60) against /, /info or /fib/25 in turn, then reads /info
(uptime, requests, heap, committed, working set, GC counts) and pauses --pause seconds (default 30). It writes
out/soak-<mode>.csv (one line per round) and out/soak-<mode>.log (the app's output), and stops early if the app stops
answering. At the end it stops the app and prints the first and last samples.

The console rests itself a few minutes after a network wake. Set PS5_KEEPAWAKE_CMD to a command that wakes it (run
every 60 s while the soak runs).
"""
import csv
import json
import os
import subprocess
import sys
import threading
import time
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
HOST = os.environ.get("PS5_HOST", "10.0.0.148")
PORT = 5000
DEPLOY = [sys.executable, os.path.join(HERE, "deploy.py")]
LOADTEST = os.path.join(ROOT, "tools", "loadtest", "bin", "Release", "net10.0", "loadtest.dll")
PATHS = ["/", "/info", "/fib/25"]
INFO_FIELDS = ["uptimeSeconds", "requests", "gcHeapMiB", "gcCommittedMiB", "gen0", "gen2", "workingSetMiB"]
KEEPAWAKE_SECONDS = 60
START_TIMEOUT_SECONDS = 120


def options(argv):
    opts = {"minutes": None, "mode": "jit", "load": 60, "pause": 30, "conns": 32}
    it = iter(argv)
    for a in it:
        if a in ("--load", "--pause", "--conns"):
            opts[a[2:]] = int(next(it))
        elif a in ("jit", "aot"):
            opts["mode"] = a
        else:
            opts["minutes"] = float(a)
    if opts["minutes"] is None:
        raise SystemExit(__doc__)
    return opts


def info():
    try:
        with urllib.request.urlopen(f"http://{HOST}:{PORT}/info", timeout=10) as r:
            return json.loads(r.read())
    except ValueError as e:  # a truncated or garbled answer counts as no answer
        raise OSError(f"bad /info answer: {e}") from e


def keep_awake(stop):
    cmd = os.environ.get("PS5_KEEPAWAKE_CMD")
    while cmd and not stop.wait(KEEPAWAKE_SECONDS):
        subprocess.run(cmd, shell=True, capture_output=True)


def start_app(mode, seconds, log_path):
    cmd = DEPLOY + (["start", "web", str(seconds)] if mode == "jit" else ["run-aot", "web", str(seconds)])
    log = open(log_path, "w", encoding="utf-8")
    proc = subprocess.Popen(cmd, stdout=log, stderr=subprocess.STDOUT, env={**os.environ, "MSYS_NO_PATHCONV": "1"})
    deadline = time.time() + START_TIMEOUT_SECONDS
    while time.time() < deadline:
        try:
            return proc, info()
        except OSError:
            if proc.poll() is not None:
                break
            time.sleep(2)
    proc.kill()
    subprocess.run(DEPLOY + ["kill"], capture_output=True)
    raise SystemExit(f"web did not answer on :{PORT}; see {log_path}")


def load_round(path, seconds, conns):
    try:
        out = subprocess.run(["dotnet", LOADTEST, f"http://{HOST}:{PORT}{path}", str(seconds), str(conns), "2"],
                             capture_output=True, text=True, timeout=seconds + 120)
    except subprocess.TimeoutExpired:
        return "loadtest timed out"
    return (out.stdout.strip().splitlines() or [out.stderr.strip()])[-1]


def main(argv):
    o = options(argv)
    if not os.path.exists(LOADTEST):
        subprocess.run(["dotnet", "build", os.path.join(ROOT, "tools", "loadtest"), "-c", "Release", "-v", "q"], check=True)
    stop = threading.Event()
    threading.Thread(target=keep_awake, args=(stop,), daemon=True).start()
    base = os.path.join(ROOT, "out", f"soak-{o['mode']}")
    end = time.time() + o["minutes"] * 60
    proc, first = start_app(o["mode"], int(o["minutes"] * 60) + 600, base + ".log")
    rows, failures = [], 0
    try:
        with open(base + ".csv", "w", newline="") as f:
            w = csv.writer(f)
            w.writerow(["round", "path", "load"] + INFO_FIELDS)
            n = 0
            while time.time() < end and failures < 2:
                path = PATHS[n % len(PATHS)]
                result = load_round(path, o["load"], o["conns"])
                try:
                    sample = info()
                    failures = 0
                except OSError as e:
                    failures += 1
                    print(f"[soak] round {n}: /info failed ({e})", flush=True)
                    time.sleep(o["pause"])
                    continue
                row = [n, path, result] + [sample.get(k, "") for k in INFO_FIELDS]
                w.writerow(row)
                f.flush()
                rows.append(sample)
                print(f"[soak] {n:4d} {path:8s} {result} | ws {sample.get('workingSetMiB')} MiB heap "
                      f"{sample.get('gcHeapMiB')} MiB gen2 {sample.get('gen2')}", flush=True)
                n += 1
                time.sleep(o["pause"])
    finally:
        stop.set()
        subprocess.run(DEPLOY + ["kill"], capture_output=True)
        try:
            proc.wait(timeout=60)
        except subprocess.TimeoutExpired:
            proc.kill()
    last = rows[-1] if rows else {}
    print(f"[soak] {len(rows)} rounds; first {json.dumps({k: first.get(k) for k in INFO_FIELDS})}")
    print(f"[soak]            last  {json.dumps({k: last.get(k) for k in INFO_FIELDS})}")
    if failures:
        raise SystemExit(f"[soak] the app stopped answering; see {base}.log")


if __name__ == "__main__":
    main(sys.argv[1:])
