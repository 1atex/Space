#!/usr/bin/env python3
"""Offline snapshots of the standard Space Docker Compose installation (Linux)."""
import argparse
from contextlib import closing
import hashlib
import io
import json
import os
from pathlib import Path
import runpy
import shutil
import sqlite3
import stat
import subprocess
import tarfile
import tempfile

LOCAL = (".env", "policy", "secrets", "downloads", "spool")
VOLUMES = ("state", "storage", "caddy_data", "caddy_config")
ROOTS = LOCAL + VOLUMES
REQUIRED = {".env", "policy/access.json", "secrets/admin", "state/sftpgo.db"}
DATABASE_FILES = {"policy/secrets/mfa.key", "policy/secrets/mfa.sqlite3", "policy/secrets/invites.sqlite3"}
TRAILER = "SPACE-SHA256"
LIMIT = 1024 * 1024


def check(ok, message):
    if not ok:
        raise ValueError(message)


def digest_entry(digest, info):
    fields = [info.name, info.isdir(), info.size, info.uid, info.gid, info.mode, int(info.mtime)]
    digest.update(json.dumps(fields, separators=(",", ":")).encode() + b"\n")


class Reader:
    def __init__(self, src, digest):
        self.src, self.digest = src, digest

    def read(self, n):
        data = self.src.read(n)
        self.digest.update(data)
        return data


def write_archive(fileobj, roots):
    digest = hashlib.sha256()
    with tarfile.open(fileobj=fileobj, mode="w|", dereference=True, bufsize=LIMIT) as tar:
        def add(src, name):
            if name == "secrets/invites.sqlite3" and src.is_symlink():
                check(src.resolve() == (roots["policy"] / "secrets/invites.sqlite3").resolve(), "Unexpected invites link")
                return
            mode = src.lstat().st_mode
            check(stat.S_ISDIR(mode) or stat.S_ISREG(mode), "Unsupported link or special file in backup")
            info = tar.gettarinfo(str(src), name)
            info.mtime = int(info.mtime)
            info.mode &= 0o777
            digest_entry(digest, info)
            if info.isdir():
                tar.addfile(info)
                tar.members.clear()
                with os.scandir(src) as entries:
                    for child in entries:
                        add(Path(child.path), name + "/" + child.name)
            else:
                with src.open("rb") as data:
                    tar.addfile(info, Reader(data, digest))
                tar.members.clear()
        for key in ROOTS:
            add(roots[key], key)
        marker = tarfile.TarInfo(TRAILER)
        marker.size = 64
        tar.addfile(marker, io.BytesIO(digest.hexdigest().encode()))


def read_archive(path, target=None, preserve=True, *, rehearsal=False):
    """Stream regular files only. A second pass on restore checks the same digest."""
    digest = hashlib.sha256()
    seen, dirs = {}, []
    finished = False
    total = 0
    with tarfile.open(path, "r|", bufsize=LIMIT) as tar:
        # Older Python versions cache TarInfo even in streaming mode. We only need names and types.
        for entry in iter(tar.next, None):
            tar.members.clear()
            check(not finished, "Data after checksum")
            if entry.name == TRAILER:
                check(entry.isreg() and entry.size == 64 and
                      tar.extractfile(entry).read() == digest.hexdigest().encode(), "Checksum mismatch")
                finished = True
                continue
            parts = entry.name.split("/")
            if os.name == "nt":
                check("\\" not in entry.name and ":" not in entry.name, "Invalid Windows path")
            check(parts[0] in ROOTS and all(x not in ("", ".", "..") for x in parts) and
                  entry.name not in seen and (entry.isdir() or entry.isreg()) and
                  (entry.isreg() or entry.size == 0) and entry.size >= 0, "Invalid archive entry")
            if len(parts) == 1:
                check(entry.isdir() == (parts[0] != ".env"), "Invalid root")
            else:
                check(seen.get("/".join(parts[:-1])), "Missing parent directory")
            check(entry.name != "secrets/invites.sqlite3", "Run bootstrap to migrate secrets/invites.sqlite3")
            if entry.name in REQUIRED or entry.name in DATABASE_FILES:
                check(entry.isreg(), f"Expected a file at {entry.name}")
            seen[entry.name] = entry.isdir()
            digest_entry(digest, entry)
            if target:
                dst = target[parts[0]].joinpath(*parts[1:])
                if entry.isdir():
                    if len(parts) > 1 or parts[0] not in VOLUMES:
                        dst.mkdir(mode=0o700)
                    else:
                        check(dst.is_dir() and not dst.is_symlink() and not any(dst.iterdir()), "Volume not empty")
                    if not rehearsal:
                        dirs.append((dst, entry))
                else:
                    src = tar.extractfile(entry)
                    with dst.open("xb") as out:
                        shutil.copyfileobj(src if rehearsal else Reader(src, digest), out, LIMIT)
                    if rehearsal:
                        # Recompute the snapshot digest from the extracted bytes.
                        with dst.open("rb") as saved:
                            reader = Reader(saved, digest)
                            while reader.read(LIMIT):
                                pass
                    else:
                        metadata(dst, entry, preserve)
            elif entry.isreg():
                src = Reader(tar.extractfile(entry), digest)
                while src.read(LIMIT):
                    pass
            total += entry.size
    check(finished and REQUIRED.union(ROOTS).issubset(seen), "Incomplete Space snapshot")
    check(("policy/secrets/mfa.key" in seen) == ("policy/secrets/mfa.sqlite3" in seen), "Missing MFA key or database")
    for folder, entry in reversed(dirs):
        metadata(folder, entry, preserve)
    return total, digest.hexdigest()


def metadata(path, entry, preserve):
    if preserve:
        os.chown(path, entry.uid, entry.gid)
    path.chmod(entry.mode & 0o777)
    os.utime(path, (entry.mtime, entry.mtime))


def docker(*args):
    return subprocess.check_output(["docker", *args], text=True).strip()


def compose(*args):
    return docker("compose", "-f", "compose.yaml", *args)


def volume(name):
    v = json.loads(docker("volume", "inspect", name))[0]
    check(v["Driver"] == "local" and not v.get("Options"), "Only local Docker volumes supported")
    folder = Path(v["Mountpoint"])
    check(folder.is_dir() and folder.resolve() == folder, "Docker volume is not local")
    return folder


def save(path):
    check(not path.exists() and not path.is_symlink(), "Choose a new backup file")
    cfg = json.loads(compose("config", "--format", "json"))
    check(cfg["name"] == "space-drive", "Expected the standard Space Compose project")
    roots = {k: Path(k).absolute() for k in LOCAL}
    roots.update({k: volume(cfg["volumes"][k]["name"]) for k in VOLUMES})
    for src in roots.values():
        check(src.exists() and not src.is_symlink() and src not in path.resolve().parents, "Missing source or nested backup")
    check(Path("access.json").resolve() == Path("policy/access.json").resolve(), "Run bootstrap before saving")
    active = compose("ps", "--status", "running", "--services").splitlines()
    check(set(active) == {"portal", "sftpgo", "caddy"} or not active, "Start or stop the complete stack before saving")
    with tempfile.NamedTemporaryFile(dir=path.parent, prefix=".space-", delete=False) as out:
        temp = Path(out.name)
        try:
            try:
                if active:
                    compose("stop", "-t", "60", "caddy", "portal", "sftpgo")
                check(not compose("ps", "--status", "running", "-q"), "Services still running")
                write_archive(out, roots)
                out.flush()
                os.fsync(out.fileno())
            finally:
                if active:
                    compose("start", "--wait", "sftpgo", "portal", "caddy")
            stats = read_archive(temp)
            os.link(temp, path)
            return stats
        finally:
            temp.unlink(missing_ok=True)


def restore(path):
    stats = read_archive(path)
    check(all(not os.path.lexists(k) for k in LOCAL + ("access.json",)), "Restore only to a clean selfhost directory")
    check(not os.environ.get("COMPOSE_PROJECT_NAME"), "Unset COMPOSE_PROJECT_NAME")
    names = {k: "space-drive_" + k for k in VOLUMES}
    existing = set(docker("volume", "ls", "--format", "{{.Name}}").splitlines())
    check(not existing.intersection(names.values()), "Space volumes already exist")
    check(not docker("ps", "-aq", "--filter", "label=com.docker.compose.project=space-drive"), "Space containers already exist")
    roots = {k: Path(k).absolute() for k in LOCAL}
    for key, name in names.items():
        docker("volume", "create", "--label", "com.docker.compose.project=space-drive",
               "--label", "com.docker.compose.volume=" + key, name)
        roots[key] = volume(name)
    check(stats == read_archive(path, roots), "Archive changed during restore")
    Path("access.json").symlink_to("policy/access.json")
    Path("secrets/invites.sqlite3").symlink_to("../policy/secrets/invites.sqlite3")
    cfg = json.loads(compose("config", "--format", "json"))
    check(cfg["name"] == "space-drive" and all(cfg["volumes"][k]["name"] == n for k, n in names.items()), "Wrong Compose project")
    compose("up", "-d", "--build", "--wait", "--wait-timeout", "150")
    return stats


def check_snapshot(root):
    check((root / "secrets/admin").stat().st_size > 0, "Empty administrator secret")
    key = root / "policy/secrets/mfa.key"
    if key.exists():
        check(key.stat().st_size == 32, "Invalid MFA key length")
    access = runpy.run_path(str(Path(__file__).resolve().parents[1] / "tools/access.py"))
    try:
        policy = json.loads((root / "policy/access.json").read_text(encoding="utf-8-sig"))
        access["plan"](policy)
    except (ValueError, KeyError, TypeError) as error:
        raise ValueError("Invalid policy/access.json") from error

    databases = [root / "state/sftpgo.db"]
    invitations = root / "policy/secrets/invites.sqlite3"
    for location in ("policy/secrets", "spool/history", "spool/send", "spool/delivery"):
        folder = root / location
        databases.extend(folder.glob("*.sqlite3"))
        for sidecar in folder.glob("*.sqlite3-*"):
            if sidecar.name.endswith(("-wal", "-journal")):
                check(sidecar.with_name(sidecar.name.rsplit("-", 1)[0]).is_file(), "Missing SQLite database")
    for db in databases:
        message = f"SQLite check failed for {db.relative_to(root)}"
        check(db.is_file() and db.stat().st_size > 0, message)
        try:
            with closing(sqlite3.connect(db.as_uri() + "?mode=ro", uri=True)) as conn:
                conn.execute("PRAGMA trusted_schema=OFF")
                check(conn.execute("SELECT 1 FROM sqlite_master WHERE type='table' LIMIT 1").fetchone(), message)
                check(conn.execute("PRAGMA integrity_check(1)").fetchone() == ("ok",), message)
                check(conn.execute("PRAGMA foreign_key_check").fetchone() is None, message)
                if db == invitations:
                    access["check_root_state"](conn, policy)
        except sqlite3.Error as error:
            raise ValueError(message) from error
    return len(databases)


def rehearse(path, target, expected=None):
    target = target.absolute()
    check(target.resolve() == target, "Use a direct path without links")
    check(Path(__file__).resolve().parent not in (target, *target.parents), "Use a directory outside selfhost")
    stats = read_archive(path)
    check(expected is None or expected.lower() == stats[1], "Unexpected snapshot digest")
    target.mkdir(mode=0o700, exist_ok=True)
    check(target.is_dir() and not target.is_symlink() and not any(target.iterdir()), "Target must be empty")
    if os.name == "posix":
        info = target.stat()
        check(info.st_uid == os.geteuid() and not (info.st_mode & 0o077), "Use a private directory (0700)")
    check(shutil.disk_usage(target).free >= stats[0], "Not enough space for rehearsal")
    with tempfile.TemporaryDirectory(dir=target, prefix=".space-drill-") as directory:
        root = Path(directory)
        roots = {name: root / name for name in ROOTS}
        for key in VOLUMES:
            roots[key].mkdir(mode=0o700)
        check(stats == read_archive(path, roots, rehearsal=True), "Archive changed during rehearsal")
        count = check_snapshot(root)
    return stats, count


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=["save", "verify", "restore", "rehearse"])
    parser.add_argument("file", type=Path)
    parser.add_argument("--target", type=Path, help="Empty private directory for a temporary rehearsal")
    parser.add_argument("--expect", help="Snapshot digest printed by save")
    args = parser.parse_args()
    path = args.file.absolute()
    os.umask(0o077)
    if args.action == "rehearse":
        if args.target is None:
            parser.error("rehearse requires --target")
        (total, checksum), count = rehearse(path, args.target, args.expect)
        print(f"Space · {total} bytes · verified {checksum} · {count} SQLite databases · rehearsal cleaned up")
        return
    if args.target is not None or args.expect is not None:
        parser.error("--target and --expect are for rehearse only")
    if args.action != "verify":
        check(os.name == "posix" and os.geteuid() == 0, "Use sudo on your Docker host")
        check(not os.environ.get("DOCKER_HOST") and docker("context", "show") == "default", "Use local Docker")
    os.chdir(Path(__file__).resolve().parent)
    total, checksum = {"save": save, "verify": read_archive, "restore": restore}[args.action](path)
    print(f"Space · {total} bytes · verified {checksum}")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError, tarfile.TarError, subprocess.CalledProcessError) as error:
        raise SystemExit(str(error)) from None
