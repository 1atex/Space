"""One-shot administration for the Veldisk bundle, without a Docker socket."""
import argparse
from contextlib import redirect_stdout
import hashlib
import json
import os
from pathlib import Path
import re
import secrets
import sys
import tempfile
import time

import backup
import bootstrap

sys.path.insert(0, str(bootstrap.TOOLS))
import access

access.API = "http://sftpgo:8080/api/v2"
access.DAV = "http://sftpgo:10080"
MARKER = Path(".veldisk-volume")
READY = Path("secrets/initialized")
SETUP = Path("policy/setup.json")
COMPLETE = Path("policy/setup-complete.json")
BACKUPS = Path("backups")
SFTP_UID = 1000


def regular(path):
    return not path.is_symlink() and path.is_file()


def directory(path, uid):
    path.mkdir(mode=0o700, exist_ok=True)
    backup.check(path.is_dir() and not path.is_symlink(), f"Invalid directory {path}")
    os.chown(path, uid, uid)
    path.chmod(0o700)


def write_private(path, text, uid=0, gid=0, mode=0o600):
    with tempfile.NamedTemporaryFile(dir=path.parent, mode="w", delete=False) as out:
        try:
            out.write(text)
            out.flush()
            os.fchown(out.fileno(), uid, gid)
            os.fchmod(out.fileno(), mode)
            os.fsync(out.fileno())
            os.replace(out.name, path)
        finally:
            Path(out.name).unlink(missing_ok=True)


def setup(code, reset=False):
    with access.writer_lock():
        if COMPLETE.exists():
            backup.check(regular(COMPLETE) and not reset, "Owner setup already completed")
            return "complete"
        if SETUP.exists() and not reset:
            backup.check(regular(SETUP), "Invalid setup file")
            return "pending"
        if reset or READY.exists():
            backup.check(regular(SETUP), "No pending owner setup")
        backup.check(re.fullmatch(r"[a-zA-Z0-9_-]{22,128}", code), "Invalid setup code")
        record = {"owner": "owner", "expires": int(time.time()) + 1800,
                  "sha256": hashlib.sha256(code.encode()).hexdigest()}
        write_private(SETUP, json.dumps(record), bootstrap.PORTAL_UID, bootstrap.PORTAL_UID)
        return "created"


def prepare(code):
    domain = bootstrap.domain_name(os.environ["SPACE_DOMAIN"])
    if bootstrap.ENV.exists():
        backup.check(regular(bootstrap.ENV) and bootstrap.ENV.read_text().strip() == "SPACE_DOMAIN=" + domain,
                     "Volume belongs to a different domain")
    else:
        write_private(bootstrap.ENV, "SPACE_DOMAIN=" + domain + "\n")
    directory(bootstrap.ADMIN.parent, 0)
    for name in backup.VOLUMES:
        directory(Path(name), SFTP_UID if name in ("state", "storage") else 0)
    directory(Path("storage/data"), SFTP_UID)
    if not READY.exists():
        bootstrap.prepare_policy()
    else:
        backup.check(regular(READY) and regular(Path("policy/access.json")) and regular(bootstrap.LOCK)
                     and regular(Path("state/sftpgo.db")), "Incomplete volume, restore a snapshot")
    bootstrap.prepare_transfers()
    if not bootstrap.ADMIN.exists():
        backup.check(not READY.exists() and not Path("state/sftpgo.db").exists(), "Missing administrator secret")
        write_private(bootstrap.ADMIN, secrets.token_urlsafe(36) + "\n", bootstrap.PORTAL_UID, SFTP_UID, 0o640)
    backup.check(regular(bootstrap.ADMIN) and bootstrap.ADMIN.read_bytes().strip(), "Invalid administrator secret")
    return setup(code)


def verify():
    with access.writer_lock():
        config = json.loads(bootstrap.ACCESS.read_text(encoding="utf-8-sig"))
        users = access.plan(config)
        if READY.exists():
            auth = access.basic(access.ADMIN, bootstrap.ADMIN.read_text().strip())
            bearer = "Bearer " + access.api(auth, "/token")["access_token"]
            try:
                access.api(bearer, "/users/" + config["owner"])
            finally:
                access.api(bearer, "/logout")
            return
        backup.check(not COMPLETE.exists() and regular(SETUP) and list(users) == ["owner"],
                     "Initial provisioning requires a fresh policy")
        passwords = json.loads(access.PASSWORDS.read_text()) if access.PASSWORDS.exists() else {}
        access.apply(config, users, passwords)
        access.verify(config, users, passwords, access.DAV)
        access.PASSWORDS.unlink(missing_ok=True)
        write_private(READY, "1\n")


def archive_path(name):
    backup.check(re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9_.-]*\.tar", name), "Invalid archive name")
    owner = Path.cwd().stat()
    BACKUPS.mkdir(mode=0o700, exist_ok=True)
    backup.check(BACKUPS.is_dir() and not BACKUPS.is_symlink(), "Invalid backups directory")
    os.chown(BACKUPS, owner.st_uid, owner.st_gid)
    BACKUPS.chmod(0o700)
    return BACKUPS / name


def snapshot(name):
    target = archive_path(name)
    backup.check(not target.exists() and regular(READY), "Not initialized or archive already exists")
    roots = {key: Path(key) for key in backup.ROOTS}
    with tempfile.NamedTemporaryFile(dir=BACKUPS, delete=False) as out:
        try:
            backup.write_archive(out, roots)
            out.flush()
            os.fsync(out.fileno())
            backup.read_archive(out.name)
            owner = Path.cwd().stat()
            os.fchown(out.fileno(), owner.st_uid, owner.st_gid)
            os.link(out.name, target)
        finally:
            Path(out.name).unlink(missing_ok=True)
    record = {"verified": int(time.time()), "bytes": target.stat().st_size}
    write_private(Path("policy/local-backup.json"), json.dumps(record),
                  bootstrap.PORTAL_UID, bootstrap.PORTAL_UID)


def restore(name):
    archive = archive_path(name)
    backup.check(regular(archive), "Missing archive")
    backup.check(set(Path.cwd().iterdir()) == {MARKER.absolute(), BACKUPS.absolute()},
                 "Restore requires an empty data volume")
    expected = backup.read_archive(archive)
    with tempfile.TemporaryDirectory(dir=".") as tmp:
        stage = Path(tmp).absolute()
        roots = {key: stage / key for key in backup.ROOTS}
        for key in backup.VOLUMES:
            roots[key].mkdir()
        backup.check(backup.read_archive(archive, roots) == expected, "Archive changed during restore")
        backup.check(regular(stage / READY), "Expected a Veldisk bundle snapshot")
        backup.check_snapshot(stage)
        domain = bootstrap.domain_name(os.environ["SPACE_DOMAIN"])
        write_private(stage / bootstrap.ENV, "SPACE_DOMAIN=" + domain + "\n")
        for key, path in roots.items():
            path.rename(key)
    bootstrap.prepare_policy()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=["prepare", "verify", "reset-code", "backup", "restore"])
    parser.add_argument("archive", nargs="?")
    args = parser.parse_args()
    os.umask(0o077)
    backup.check(regular(MARKER), "Missing volume marker")
    if args.command in ("prepare", "reset-code"):
        code = sys.stdin.readline(132).strip()
        with redirect_stdout(sys.stderr):
            status = prepare(code) if args.command == "prepare" else setup(code, reset=True)
        print("setup=" + status)
    elif args.command == "verify":
        verify()
    elif not args.archive:
        parser.error("Missing archive name")
    elif args.command == "backup":
        snapshot(args.archive)
    else:
        restore(args.archive)


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, KeyError, argparse.ArgumentTypeError) as error:
        sys.exit(f"Veldisk: {error}")
