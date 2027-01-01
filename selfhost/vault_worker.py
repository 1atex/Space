#!/usr/bin/env python3
"""Restic catalog and single-file recovery for the portal's private queue."""
import argparse
import datetime as dt
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import tempfile
import threading
import time
from concurrent.futures import ThreadPoolExecutor

GIB = 1 << 30
MAX_ITEMS = 10000
JOB = re.compile(r"[a-f0-9]{32}")
SNAPSHOT = re.compile(r"[a-f0-9]{64}")
WORKSPACE = re.compile(r"ws_[a-f0-9]{24}_(ready|inbox|p[a-f0-9]{24})")


class Problem(Exception):
    pass


def now():
    return time.time_ns() // 1_000_000


def timestamp(text):
    return int(dt.datetime.fromisoformat(text.replace("Z", "+00:00")).timestamp() * 1000)


def write_json(path, data):
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as f:
        try:
            f.write(json.dumps(data, ensure_ascii=False).encode())
            f.close()
            os.replace(f.name, path)
        finally:
            Path(f.name).unlink(missing_ok=True)


def valid_name(s):
    return (s and s not in (".", "..") and not s.endswith((" ", "."))
            and not re.search(r'[\x00-\x1f/\\:*?"<>|]', s)
            and not s.lower().startswith(".space-") and len(s.encode()) <= 255)


def active_roots(policy):
    return {f["id"]: f["name"] for f in policy["spaces"]
            if re.fullmatch(r"[a-z0-9][a-z0-9_-]{0,62}", f["id"])
            and not WORKSPACE.fullmatch(f["id"]) and valid_name(f["name"])}


def parts(path):
    if path == "/":
        return []
    if not path.startswith("/") or not all(valid_name(s) for s in path[1:].split("/")):
        raise Problem("missing")
    return path[1:].split("/")


class Vault:
    def __init__(self, cfg):
        self.cfg = cfg
        self.queue = cfg.queue
        self.status = {"online": False, "checkedAt": 0, "lastSuccess": 0, "snapshots": [],
                       "usedBytes": 0, "limitBytes": cfg.limit, "error": "offline"}
        self.lock = threading.RLock()
        self.saving = threading.Lock()
        self.extracting = threading.Lock()
        self.last_save = None

    def execute(self, *args, timeout=100):
        return subprocess.check_output([self.cfg.restic, *args], timeout=timeout, stderr=subprocess.DEVNULL)

    def publish(self):
        with self.lock:
            self.status["busy"] = self.saving.locked()
            self.status["verifiedAt"] = int(self.cfg.verified.stat().st_mtime * 1000) if self.cfg.verified.exists() else 0
            self.status["nextRun"] = ((now() // self.cfg.interval) + 1) * self.cfg.interval if self.cfg.interval else 0
            write_json(self.queue / "status.json", self.status)

    def refresh(self):
        try:
            raw = json.loads(self.execute("snapshots", "--json", "--host", self.cfg.host, "--tag", self.cfg.tag))
            snapshots = []
            for item in raw:
                if not SNAPSHOT.fullmatch(item["id"]) or self.cfg.storage not in item["paths"]:
                    continue
                meta = item.get("summary", {})
                snapshots.append(dict(id=item["id"], at=timestamp(item["time"]),
                                      bytes=meta.get("total_bytes_processed", 0), files=meta.get("total_files_processed", 0)))
            snapshots.sort(key=lambda i: i["at"], reverse=True)
            latest = snapshots[0]["at"] if snapshots else 0
            used = sum(i.get("summary", {}).get("data_added_packed", 0) for i in raw)
            stale = self.cfg.interval and now() - latest > self.cfg.interval * 2
            with self.lock:
                self.status.update(online=True, checkedAt=now(), snapshots=snapshots[:5000],
                                   lastSuccess=latest, usedBytes=used, error="stale" if stale else "")
        except Exception as exc:
            print("Catalog:", type(exc).__name__, flush=True)
            with self.lock:
                self.status.update(online=False, checkedAt=now(), error="offline")
        self.publish()

    def roots(self, snapshot):
        current = active_roots(json.loads(self.cfg.policy.read_bytes()))
        old = active_roots(json.loads(self.execute("dump", snapshot, self.cfg.saved_policy)))
        return {name: key for key, name in current.items() if key in old}

    def listing(self, snapshot, parent):
        command = [self.cfg.restic, "ls", "--json", snapshot, parent]
        rows = {}
        with subprocess.Popen(command, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL) as proc:
            timer = threading.Timer(150, proc.kill)
            timer.start()
            try:
                for line in proc.stdout:
                    row = json.loads(line)
                    filename = row.get("name", "")
                    if (row.get("type") not in ("dir", "file") or not valid_name(filename)
                            or row.get("path") != parent + "/" + filename):
                        continue
                    if len(rows) >= MAX_ITEMS:
                        raise Problem("too_many")
                    rows[filename] = dict(dir=row["type"] == "dir", size=row.get("size", 0),
                                          modified=timestamp(row["mtime"]))
                if proc.wait():
                    raise Problem("missing")
            finally:
                timer.cancel()
                if proc.poll() is None:
                    proc.kill()
        return rows

    def extract(self, job, snapshot, source, size):
        if not 0 <= size <= 64 * GIB:
            raise Problem("too_large")
        with self.extracting:
            if shutil.disk_usage(self.queue).free < size * 2 + GIB:
                raise Problem("no_space")
            checksum = hashlib.sha256()
            count = 0
            command = [self.cfg.restic, "dump", snapshot, source]
            with tempfile.NamedTemporaryFile(dir=self.queue, delete=False) as f:
                try:
                    with subprocess.Popen(command, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL) as proc:
                        timer = threading.Timer(5400, proc.kill)
                        timer.start()
                        try:
                            for chunk in iter(lambda: proc.stdout.read(1024 * 1024), b""):
                                count += len(chunk)
                                if count > size:
                                    raise Problem("failed")
                                f.write(chunk)
                                checksum.update(chunk)
                            if proc.wait() or count != size:
                                raise Problem("failed")
                        finally:
                            timer.cancel()
                            if proc.poll() is None:
                                proc.kill()
                    f.close()
                    os.replace(f.name, self.queue / (job + ".data"))
                finally:
                    Path(f.name).unlink(missing_ok=True)
            return checksum.hexdigest()

    def save(self):
        if not self.saving.acquire(False):
            raise Problem("busy")
        try:
            if self.last_save and time.monotonic() - self.last_save < 60:
                raise Problem("busy")
            self.last_save = time.monotonic()
            self.publish()
            subprocess.run([self.cfg.save], check=True, stdout=subprocess.DEVNULL, timeout=86400)
            self.refresh()
            return dict(state="done")
        finally:
            self.saving.release()
            self.publish()

    def perform(self, job, request):
        if not JOB.fullmatch(job) or request.get("job") != job:
            raise Problem("failed")
        action = request["action"]
        if action == "save":
            return self.save()
        snapshot = request["snapshot"]
        if action not in ("list", "restore") or not SNAPSHOT.fullmatch(snapshot):
            raise Problem("missing")
        if not any(s["id"] == snapshot for s in self.status["snapshots"]):
            raise Problem("missing")
        elements = parts(request["path"])
        roots = self.roots(snapshot)
        if not elements and action == "list":
            return dict(state="done", items=[dict(path="/" + name, dir=True, size=0, modified=0)
                                             for name in sorted(roots, key=str.casefold)])
        if not elements or elements[0] not in roots:
            raise Problem("missing")
        root = roots[elements[0]]
        if action == "restore" and len(elements) < 2:
            raise Problem("missing")
        rel = elements[1:-1] if action == "restore" else elements[1:]
        parent = "/".join([self.cfg.storage.rstrip("/"), "spaces", root, *rel])
        rows = self.listing(snapshot, parent)
        if action == "list":
            names = sorted(rows, key=lambda n: (not rows[n]["dir"], n.casefold()))
            return dict(state="done", items=[dict(path=request["path"] + "/" + n, **rows[n]) for n in names])
        name = elements[-1]
        if name not in rows or rows[name]["dir"]:
            raise Problem("missing")
        size = rows[name]["size"]
        digest = self.extract(job, snapshot, parent + "/" + name, size)
        return dict(state="ready", path=request["path"], rootId=root, size=size, sha256=digest)

    def handle(self, file):
        job = file.stem
        try:
            info = file.lstat()
            if not stat.S_ISREG(info.st_mode) or info.st_size > 32768:
                raise Problem("failed")
            with os.fdopen(os.open(file, os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_NONBLOCK", 0)), "rb") as f:
                result = self.perform(job, json.loads(f.read(32769)))
        except Problem as exc:
            result = dict(state="error", error=str(exc))
        except Exception as exc:
            print("Job:", type(exc).__name__, flush=True)
            result = dict(state="error", error="failed")
        write_json(file.with_suffix(".json"), result)
        file.unlink(missing_ok=True)

    def serve(self):
        refresh_at = 0
        with ThreadPoolExecutor(4) as pool:
            jobs = {}
            while True:
                if time.monotonic() >= refresh_at:
                    self.refresh()
                    refresh_at = time.monotonic() + 300
                for path, future in list(jobs.items()):
                    if future.done():
                        future.result()
                        del jobs[path]
                for path in self.queue.iterdir():
                    if not JOB.fullmatch(path.stem) or path in jobs:
                        continue
                    if path.suffix not in (".req", ".run", ".json", ".data"):
                        continue
                    try:
                        age = time.time() - path.lstat().st_mtime
                        if age > 7200:
                            path.unlink(missing_ok=True)
                        elif path.suffix == ".run":
                            write_json(path.with_suffix(".json"), dict(state="error", error="failed"))
                            path.unlink(missing_ok=True)
                        elif path.suffix == ".req" and len(jobs) < 4:
                            running = path.with_suffix(".run")
                            os.replace(path, running)
                            jobs[running] = pool.submit(self.handle, running)
                    except FileNotFoundError:
                        continue
                time.sleep(1)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("queue", "policy", "verified", "restic", "save"):
        parser.add_argument("--" + name, type=Path, required=True)
    parser.add_argument("--storage", default="/srv/sftpgo/data")
    parser.add_argument("--saved-policy", default="/policy/access.json")
    parser.add_argument("--host", required=True)
    parser.add_argument("--tag", required=True)
    parser.add_argument("--limit", type=int, default=0, help="Repository limit in bytes")
    parser.add_argument("--interval", type=int, default=0, help="Scheduled interval in seconds, aligned to UTC epoch")
    cfg = parser.parse_args()
    cfg.interval *= 1000
    os.umask(0o077)
    Vault(cfg).serve()


if __name__ == "__main__":
    main()
