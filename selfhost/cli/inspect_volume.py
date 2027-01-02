"""Run via the installed maintenance image, including on 0.20 volumes."""
import json
import os
from pathlib import Path
import shutil
import sys
import tempfile
import time

sys.path.insert(0, "/app/selfhost")
import container_admin as admin


def transfers():
    basic = admin.access.basic(admin.access.ADMIN, admin.bootstrap.ADMIN.read_text().strip())
    bearer = "Bearer " + admin.access.api(basic, "/token")["access_token"]
    try:
        connections = admin.access.api(bearer, "/connections") or []
        return sum(len(conn.get("active_transfers") or conn.get("transfers") or []) for conn in connections)
    finally:
        admin.access.api(bearer, "/logout")


def estimate(path):
    stat = path.lstat()
    if path.is_symlink():
        if path == Path("secrets/invites.sqlite3"):
            return 0, 0
        raise ValueError("unexpected link in backup source")
    size = 2048 + (stat.st_size + 511) // 512 * 512
    if path.is_dir():
        count = 0
        with os.scandir(path) as entries:
            for entry in entries:
                child_size, recent = estimate(Path(entry.path))
                size += child_size
                count += recent
        return size, count
    recent = path.parts[0] == "spool" and path.suffix == ".part" and time.time() - stat.st_mtime < 15
    return size, int(recent)


def inspect_volume():
    required = 256 << 20
    active = transfers()
    for key in admin.backup.ROOTS:
        size, recent = estimate(Path(key))
        required += size
        active += recent
    target = admin.BACKUPS if admin.BACKUPS.exists() else Path.cwd()
    if target.is_symlink() or not target.is_dir():
        raise ValueError("invalid backup destination")
    return {"required": required, "free": shutil.disk_usage(target).free, "active": active}


def write_probe():
    payload = os.urandom(64)
    with tempfile.TemporaryDirectory(dir="storage/data", prefix=".veldisk-test-") as directory:
        path = Path(directory) / "probe"
        with path.open("xb") as handle:
            handle.write(payload)
            handle.flush()
            os.fsync(handle.fileno())
        if path.read_bytes() != payload:
            raise OSError("storage verification failed")


if __name__ == "__main__":
    try:
        if not admin.regular(admin.READY) or admin.MARKER.read_text().strip() != sys.argv[2]:
            raise ValueError("missing or changed disk")
        if sys.argv[1] == "probe":
            write_probe()
        else:
            print(json.dumps(inspect_volume()))
    except (OSError, ValueError, KeyError) as error:
        sys.exit(f"Veldisk maintenance check failed: {error}")
