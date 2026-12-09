"""Minimal client for the PS5 Web File Manager payload (:8888): list, mkdir, upload. Standard library only.

The upload uses the same three steps as the web UI: prepare, one raw octet-stream request per file, finish.
"""
import json
import os
import urllib.error
import urllib.parse
import urllib.request


class WfmError(RuntimeError):
    pass


class Wfm:
    def __init__(self, host: str, port: int = 8888) -> None:
        self.base = f"http://{host}:{port}"

    def _request(self, url: str, data=None, headers=None, method: str = "POST", timeout: float = 30):
        req = urllib.request.Request(url, data=data, headers=headers or {}, method=method)
        try:
            return urllib.request.urlopen(req, timeout=timeout)
        except urllib.error.HTTPError as e:
            raise WfmError(f"HTTP {e.code} from {url}: {e.read().decode(errors='replace')[:300]}") from e

    def _json(self, resp) -> dict:
        data = json.load(resp)
        if not data.get("ok"):
            raise WfmError(f"file manager error: {data}")
        return data

    def call(self, endpoint: str, **params) -> dict:
        query = f"?{urllib.parse.urlencode(params)}" if params else ""
        return self._json(self._request(f"{self.base}{endpoint}{query}", data=b""))

    def call_form(self, endpoint: str, **params) -> dict:
        body = urllib.parse.urlencode(params).encode()
        headers = {"Content-Type": "application/x-www-form-urlencoded"}
        return self._json(self._request(f"{self.base}{endpoint}", data=body, headers=headers))

    def list(self, path: str) -> list:
        return self.call("/api/list", path=path)["entries"]

    def mkdir(self, parent: str, name: str) -> None:
        self.call("/api/mkdir", path=parent, name=name)

    def put(self, local: str, remote_dir: str, overwrite: bool = True) -> None:
        name = os.path.basename(local)
        size = os.path.getsize(local)
        flag = "1" if overwrite else "0"
        task = self.call_form("/api/upload/prepare", path=remote_dir, src=name, total=size, count=1,
                              rels=name, sizes=str(size), overwrite=flag)
        headers = {
            "Content-Type": "application/octet-stream",
            "Content-Length": str(size),
            "X-WFM-Task-ID": str(task["task_id"]),
            "X-WFM-Path": urllib.parse.quote(remote_dir, safe=""),
            "X-WFM-Rel": urllib.parse.quote(name, safe=""),
            "X-WFM-Size": str(size),
            "X-WFM-Overwrite": flag,
        }
        with open(local, "rb") as f:
            self._request(f"{self.base}/api/upload-file", data=f, headers=headers, timeout=3600).read()
        self.call("/api/upload/finish", task_id=task["task_id"])
