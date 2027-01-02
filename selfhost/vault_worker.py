#!/usr/bin/env python3
"""Restic catalog, file and directory recovery for the portal's private queue."""
import argparse
from contextlib import closing, contextmanager
import datetime as dt
import errno
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import sqlite3
import stat
import subprocess
import tarfile
import tempfile
import threading
import time
import unicodedata
from concurrent.futures import ThreadPoolExecutor

GIB = 1 << 30
MAX_ITEMS = 10000
MAX_TREE = 50000
MAX_MANIFEST = 32 << 20
MAX_TREE_BYTES = 64 * GIB
DEVICE_NAME = re.compile(r"(con|prn|aux|nul|com[0-9]|lpt[0-9])([.]|$)", re.I)
JOB = re.compile(r"[a-f0-9]{32}")
SNAPSHOT = re.compile(r"[a-f0-9]{64}")
WORKSPACE = re.compile(r"ws_[a-f0-9]{24}_(ready|inbox|p[a-f0-9]{24})")


class Problem(Exception):
    pass


def now():
    return time.time_ns() // 1_000_000


def timestamp(text):
    # restic emits nanoseconds. Older Python runtimes accept up to microseconds.
    text = re.sub(r"\.(\d+)", lambda m: "." + m[1][:6].ljust(6, "0"), text, count=1)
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


def tree_name(name):
    if (any(unicodedata.category(c) in ("Cf", "Cc", "Cs") for c in name)
            or not valid_name(name) or name != name.strip() or DEVICE_NAME.match(name)):
        raise Problem("tree_invalid")


def private_stage(name, flags):
    return os.open(name, flags, 0o600)


class Tree:
    """Index the selection once on disk. Archive entries are never used as local filenames."""
    def __init__(self, db, source, path, progress):
        self.db = db
        self.source = source
        self.path = path
        self.progress = progress
        self.next_report = 0
        self.files = self.dirs = self.size = 0
        db.executescript("""
            PRAGMA journal_mode=OFF;
            PRAGMA cache_size=-1024;
            CREATE TABLE entries (
                name TEXT PRIMARY KEY, folded TEXT UNIQUE, directory INTEGER, size INTEGER,
                modified INTEGER, offset INTEGER, digest TEXT
            );
        """)

    def report(self, files, dirs, size):
        if time.monotonic() >= self.next_report:
            write_json(self.progress, {"files": files, "dirs": dirs, "size": size})
            self.next_report = time.monotonic() + 1

    def scan(self, stream):
        root_seen = False
        path_bytes = 0
        for line in iter(lambda: stream.readline(65537), b""):
            if len(line) > 65536:
                raise Problem("tree_invalid")
            row = json.loads(line)
            if row.get("struct_type", row.get("message_type")) == "snapshot":
                continue
            full = row.get("path", "")
            if full == self.source:
                if root_seen or row.get("type") != "dir":
                    raise Problem("missing")
                root_seen = True
                continue
            if not full.startswith(self.source + "/") or row.get("type") not in ("dir", "file"):
                raise Problem("tree_invalid")
            rel = full[len(self.source) + 1:]
            parent, _, name = rel.rpartition("/")
            tree_name(name)
            if rel.startswith("/") or name != row.get("name"):
                raise Problem("tree_invalid")
            # Recursive restic ls visits each parent before its children.
            if parent and not self.db.execute(
                    "SELECT 1 FROM entries WHERE name=? AND directory=1", (parent,)).fetchone():
                raise Problem("tree_invalid")
            length = len((self.path + "/" + rel).encode())
            path_bytes += length
            if (self.files + self.dirs >= MAX_TREE or path_bytes > MAX_MANIFEST
                    or length > 4096 or rel.count("/") >= 128):
                raise Problem("tree_many")
            directory = row["type"] == "dir"
            size = row.get("size", 0)
            if type(size) is not int or size < 0 or (directory and size):
                raise Problem("tree_invalid")
            if self.size + size > MAX_TREE_BYTES:
                raise Problem("too_large")
            try:
                self.db.execute("INSERT INTO entries VALUES (?,?,?,?,?,NULL,NULL)",
                                (rel, rel.casefold(), directory, size, timestamp(row["mtime"])))
            except sqlite3.IntegrityError:
                raise Problem("tree_invalid") from None
            self.files += not directory
            self.dirs += directory
            self.size += size
        if not root_seen:
            raise Problem("missing")

    def pack(self, stream, target):
        prefix = self.source.lstrip("/") + "/"
        checksum = hashlib.sha256()
        files = dirs = offset = 0
        self.next_report = 0
        with tarfile.open(fileobj=stream, mode="r|", bufsize=128 << 10) as archive:
            for item in archive:
                # Python <3.13 caches headers even in sequential mode.
                archive.members.clear()
                if (not item.name.startswith(prefix) or item.type not in
                        (tarfile.DIRTYPE, tarfile.REGTYPE, tarfile.AREGTYPE) or item.sparse is not None):
                    raise Problem("tree_invalid")
                name = item.name[len(prefix):]
                expected = self.db.execute(
                    "SELECT directory,size FROM entries WHERE name=? AND offset IS NULL", (name,)
                ).fetchone()
                if expected != (item.isdir(), item.size):
                    raise Problem("tree_invalid")
                start = offset
                digest = hashlib.sha256()
                if item.isdir():
                    dirs += 1
                else:
                    with archive.extractfile(item) as f:
                        for chunk in iter(lambda: f.read(256 << 10), b""):
                            target.write(chunk)
                            checksum.update(chunk)
                            digest.update(chunk)
                            offset += len(chunk)
                            self.report(files, dirs, offset)
                    if offset - start != item.size:
                        raise Problem("failed")
                    files += 1
                self.db.execute("UPDATE entries SET offset=?, digest=? WHERE name=?",
                                (start, digest.hexdigest(), name))
        if (files, dirs, offset) != (self.files, self.dirs, self.size):
            raise Problem("failed")
        return checksum.hexdigest()

    def manifest(self, target, restore):
        digest = hashlib.sha256()
        rows = self.db.execute("SELECT name,directory,size,modified,offset,digest FROM entries ORDER BY rowid")
        for name, directory, size, modified, offset, sha in rows:
            item = dict(path=self.path + "/" + name, dir=bool(directory), size=size, modified=modified)
            if restore and not directory:
                item.update(offset=offset, sha256=sha)
            line = (json.dumps(item, separators=(",", ":"), ensure_ascii=False) + "\n").encode()
            if target.tell() + len(line) > MAX_MANIFEST:
                raise Problem("tree_many")
            target.write(line)
            digest.update(line)
        return digest.hexdigest()


class Vault:
    def __init__(self, cfg):
        self.cfg = cfg
        self.queue = cfg.queue
        self.status = {"online": False, "checkedAt": 0, "lastSuccess": 0, "snapshots": [], "tree": True,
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

    @contextmanager
    def stream(self, *args, timeout):
        command = [self.cfg.restic, *args]
        with subprocess.Popen(command, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL) as proc:
            timer = threading.Timer(timeout, proc.kill)
            timer.start()
            try:
                yield proc.stdout
                if proc.wait():
                    raise Problem("failed")
            finally:
                timer.cancel()
                if proc.poll() is None:
                    proc.kill()

    def tree(self, job, snapshot, source, root, path, restore):
        progress = self.queue / (job + ".progress")
        packing = self.queue / (job + ".packing")
        listing = self.queue / (job + ".listing")
        for part in parts(path):
            tree_name(part)
        if len(path.encode()) > 4096:
            raise Problem("tree_many")
        try:
            # SQLite deletes its private temporary database when the connection closes.
            with closing(sqlite3.connect("")) as db:
                tree = Tree(db, source, path, progress)
                with self.stream("ls", "--json", "--recursive", snapshot, source, timeout=300) as stream:
                    tree.scan(stream)
                result = dict(state="ready", path=path, rootId=root, size=tree.size,
                              files=tree.files, dirs=tree.dirs)
                if restore:
                    with self.extracting:
                        if shutil.disk_usage(self.queue).free < tree.size * 2 + GIB:
                            raise Problem("no_space")
                        with open(packing, "xb", opener=private_stage) as out:
                            with self.stream("dump", "--archive", "tar", snapshot, source, timeout=5400) as stream:
                                result["sha256"] = tree.pack(stream, out)
                with open(listing, "xb", opener=private_stage) as out:
                    result["manifestSha256"] = tree.manifest(out, restore)
                if active_roots(json.loads(self.cfg.policy.read_bytes())).get(root) != parts(path)[0]:
                    raise Problem("missing")
                if restore:
                    os.replace(packing, self.queue / (job + ".data"))
                os.replace(listing, self.queue / (job + ".manifest"))
                return result
        except OSError as exc:
            if exc.errno in (errno.ENOSPC, errno.EDQUOT):
                raise Problem("no_space") from None
            raise
        finally:
            for partial in (progress, packing, listing):
                partial.unlink(missing_ok=True)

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
        if action not in ("list", "restore", "tree", "restore-tree") or not SNAPSHOT.fullmatch(snapshot):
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
        if action in ("tree", "restore-tree"):
            if request.get("rootId", root) != root:
                raise Problem("missing")
            return self.tree(job, snapshot, parent, root, request["path"], action == "restore-tree")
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
                    if path.suffix not in (".req", ".run", ".json", ".data", ".progress",
                                           ".packing", ".listing", ".manifest", ".preview"):
                        continue
                    try:
                        age = time.time() - path.lstat().st_mtime
                        if age > 7200:
                            path.unlink(missing_ok=True)
                        elif path.suffix == ".run":
                            for suffix in (".progress", ".packing", ".listing"):
                                path.with_suffix(suffix).unlink(missing_ok=True)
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
