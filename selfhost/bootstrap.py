#!/usr/bin/env python3
"""Bring up a single Space instance on a Linux host with Docker Compose."""
import argparse
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import subprocess
import sys

HERE = Path(__file__).resolve().parent
TOOLS = HERE.parent / "tools"
ADMIN = Path("secrets/admin")
ACCESS = Path("access.json")
ENV = Path(".env")
POLICY = Path("policy")
LOCK = ADMIN.parent / "membership.lock"
DATABASE = ADMIN.parent / "invites.sqlite3"
PORTAL_UID = 65532
SPOOL = Path("spool")
DOWNLOADS = Path("downloads")
OLD_CLIENT = HERE.parent / "portal" / "static" / "Space.exe"

# The one-off container receives the initial password on stdin. The normal
# container never receives it and docker inspect contains no password value.
INIT = """
IFS= read -r SFTPGO_DEFAULT_ADMIN_PASSWORD
test -n "$SFTPGO_DEFAULT_ADMIN_PASSWORD"
export SFTPGO_DEFAULT_ADMIN_PASSWORD
export SFTPGO_DEFAULT_ADMIN_USERNAME=space-admin
export SFTPGO_DATA_PROVIDER__CREATE_DEFAULT_ADMIN=true
sftpgo serve &
pid=$!
trap 'kill -TERM "$pid" 2>/dev/null || true; wait "$pid" || true' EXIT
i=0
until wget -T 2 -q -O /dev/null http://127.0.0.1:8080/healthz; do
    kill -0 "$pid"
    i=$((i + 1))
    [ "$i" -lt 45 ] || exit 1
    sleep 1
done
"""


def compose(*args, capture=False, stdin=None):
    cmd = ["docker", "compose", "-f", "compose.yaml", *args]
    return subprocess.run(cmd, check=True, stdout=subprocess.PIPE if capture else None,
                          text=True, stdin=stdin).stdout


def domain_name(value):
    hostname = value.lower()
    label = r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?"
    labels = hostname.split(".")
    if (len(hostname) > 253 or len(labels) < 2 or labels[-1].isdigit()
            or any(not re.fullmatch(label, part) for part in labels)):
        raise argparse.ArgumentTypeError("Укажите домен без https://, порта и пути")
    return hostname


def _private(path):
    """Give the non-root container access only to its own state."""
    if path.is_symlink() or not (path.is_dir() or path.is_file()):
        sys.exit(f"Проверьте тип файла или каталога {path}.")
    os.chown(path, PORTAL_UID, PORTAL_UID, follow_symlinks=False)
    path.chmod(0o700 if path.is_dir() else 0o600)


def _migrate(source, target):
    """Keep the CLI path stable while the portal atomically replaces the target."""
    link = os.path.relpath(target, source.parent)
    if target.is_symlink() or (target.exists() and not target.is_file()):
        sys.exit(f"Проверьте путь {target}.")
    if source.is_symlink():
        if os.readlink(source) != link:
            sys.exit(f"Неизвестная символическая ссылка {source}.")
        return
    if source.exists():
        if not source.is_file() or (target.exists() and not target.samefile(source)):
            sys.exit(f"Конфликт данных в {source} и {target}. Проверьте обе копии.")
        if not target.exists():
            # Keep source intact until the symlink has been created successfully.
            os.link(source, target)
    temp = source.with_name("." + source.name + "." + secrets.token_hex(8))
    temp.symlink_to(link)
    try:
        os.replace(temp, source)
    finally:
        temp.unlink(missing_ok=True)


def prepare_policy():
    for folder in (POLICY, POLICY / "secrets"):
        folder.mkdir(mode=0o700, exist_ok=True)
        _private(folder)
    for name in ("admin", "membership.lock"):
        mount = POLICY / "secrets" / name
        if mount.is_symlink() or (mount.exists() and not mount.is_file()):
            sys.exit(f"Проверьте точку монтирования {mount}.")
    if LOCK.is_symlink():
        sys.exit(f"Нельзя использовать ссылку {LOCK}.")
    LOCK.touch(mode=0o600, exist_ok=True)
    _private(LOCK)
    target = POLICY / "access.json"
    if not ACCESS.exists() and not ACCESS.is_symlink() and not target.exists():
        if ADMIN.exists():
            sys.exit("Отсутствует access.json. Восстановите файл с настройками пользователей.")
        with target.open("xb") as f:
            f.write((TOOLS / "access.example.json").read_bytes())
        print("Создан policy/access.json из примера.", flush=True)
    _migrate(ACCESS, target)
    _private(target)
    try:
        config = json.loads(target.read_text(encoding="utf-8-sig"))
        for space in config["spaces"]:
            name = space["name"]
            if not isinstance(name, str):
                raise ValueError("name должно быть строкой")
            if name.casefold() in {"space", "_space", "api", "web", "static", "openapi"}:
                raise ValueError(f"Имя «{name}» зарезервировано. Измените name папки, сохранив id.")
    except (ValueError, KeyError, TypeError) as error:
        sys.exit(f"Проверьте {target}. {error}")
    if not DATABASE.is_symlink() and any(
        Path(str(DATABASE) + suffix).exists() for suffix in ("-wal", "-shm", "-journal")
    ):
        sys.exit("Перед переносом базы приглашений закройте старый портал и проверьте журнал SQLite.")
    target_db = POLICY / "secrets" / DATABASE.name
    _migrate(DATABASE, target_db)
    if target_db.exists():
        _private(target_db)


def prepare_transfers():
    SPOOL.mkdir(mode=0o700, exist_ok=True)
    _private(SPOOL)
    DOWNLOADS.mkdir(mode=0o755, exist_ok=True)
    client = DOWNLOADS / "Space.exe"
    if DOWNLOADS.is_symlink() or client.is_symlink() or (client.exists() and not client.is_file()):
        sys.exit("Для downloads и downloads/Space.exe нужны обычный каталог и файл.")
    DOWNLOADS.chmod(0o755)
    if not client.exists() and OLD_CLIENT.is_file() and not OLD_CLIENT.is_symlink():
        # Never overwrite a newer package or remove anything from the old static tree.
        temp = DOWNLOADS / (".client-" + secrets.token_hex(8))
        try:
            with OLD_CLIENT.open("rb") as src, temp.open("xb") as dst:
                shutil.copyfileobj(src, dst, length=1024 * 1024)
                dst.flush()
                os.fsync(dst.fileno())
            os.link(temp, client)
        finally:
            temp.unlink(missing_ok=True)
        print("Сборка Windows скопирована в downloads/Space.exe.")
    if client.exists():
        client.chmod(0o644)


def configure(domain):
    if ENV.is_symlink():
        sys.exit("Для .env нужен обычный файл.")
    if ENV.exists():
        values = [line.split("=", 1)[1] for line in ENV.read_text().splitlines()
                  if line.startswith("SPACE_DOMAIN=")]
        if len(values) != 1 or domain_name(values[0]) != domain:
            sys.exit("Укажите тот же домен, что в .env, или сначала обновите SPACE_DOMAIN в .env.")
    else:
        with ENV.open("x") as f:
            f.write("SPACE_DOMAIN=" + domain + "\n")
    os.environ["SPACE_DOMAIN"] = domain
    compose("config", "--quiet")
    folder = ADMIN.parent
    folder.mkdir(mode=0o700, exist_ok=True)
    if folder.is_symlink() or ADMIN.is_symlink():
        sys.exit("Для secrets и secrets/admin нужны обычный каталог и файл.")
    folder.chmod(0o700)
    prepare_policy()
    prepare_transfers()
    if not ADMIN.exists():
        known = subprocess.check_output(
            ["docker", "volume", "ls", "--format", "{{.Name}}"], text=True
        ).splitlines()
        if "space-drive_state" in known or (folder / "users.json").exists():
            sys.exit("Сервер уже настроен. Восстановите secrets/admin из резервной копии.")
        with ADMIN.open("x") as f:
            f.write(secrets.token_urlsafe(36) + "\n")
    _private(ADMIN)
    if not ADMIN.read_bytes().strip():
        sys.exit("Пустой secrets/admin. Восстановите его перед запуском.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("domain", type=domain_name, help="drive.example.org")
    args = parser.parse_args()
    if os.name != "posix" or os.geteuid() != 0:
        parser.error("Запустите установщик на Linux с sudo.")
    os.chdir(HERE)
    os.umask(0o077)
    configure(args.domain)
    if not compose("ps", "--status", "running", "-q", "sftpgo", capture=True).strip():
        with ADMIN.open("rb") as password:
            compose("run", "--rm", "-T", "--no-deps", "sftpgo", "sh", "-ec", INIT,
                    stdin=password)
    compose("up", "-d", "--wait", "--wait-timeout", "75", "sftpgo")
    for action in ("apply", "verify"):
        subprocess.run([sys.executable, TOOLS / "access.py", action], check=True)
    # Build before replacing the running portal. One process owns the upload spool.
    compose("build", "portal")
    compose("up", "-d", "--no-deps", "--wait", "--wait-timeout", "90", "portal")
    compose("up", "-d", "--no-deps", "--force-recreate", "--wait", "caddy")
    print(f"Веб-клиент https://{args.domain}/space/")
    print("Учётные данные сохранены в secrets/. Проверьте HTTPS после выпуска сертификата.")


if __name__ == "__main__":
    try:
        main()
    except (subprocess.CalledProcessError, OSError, argparse.ArgumentTypeError) as error:
        sys.exit(f"Ошибка установки. {error}")
