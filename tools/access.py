#!/usr/bin/env python3
"""Manage a dedicated SFTPGo 2.8 instance and verify the resulting WebDAV view."""
import argparse
import base64
from contextlib import contextmanager, nullcontext
import json
import os
from pathlib import Path
import re
import secrets
import sys
import tempfile
from urllib.error import HTTPError
from urllib.parse import quote, unquote, urlsplit
from urllib.request import build_opener, HTTPRedirectHandler, ProxyHandler, Request
import xml.etree.ElementTree as ET

API = "http://127.0.0.1:19841/api/v2"
DAV = "http://127.0.0.1:19842"
DATA = "/srv/sftpgo/data"
PASSWORDS = Path("secrets/users.json")
MARK = os.environ.get("SPACE_MANAGED_MARK", "Managed by Space")
ADMIN = os.environ.get("SPACE_ADMIN_USER", "space-admin")
READ = ["list", "download"]
WRITE = READ + ["upload", "overwrite", "delete", "rename", "create_dirs", "copy", "chtimes"]


@contextmanager
def writer_lock():
    """Serialize portal and CLI writers, including the read of access.json."""
    with open("secrets/membership.lock", "a+b") as lock:
        if os.name == "posix":
            import fcntl
            fcntl.flock(lock, fcntl.LOCK_EX)
        else:
            import msvcrt
            lock.seek(0)
            msvcrt.locking(lock.fileno(), msvcrt.LK_LOCK, 1)
        yield


def require(condition, message):
    if not condition:
        raise ValueError(message)


def identifier(value):
    require(isinstance(value, str) and re.fullmatch(r"[a-z0-9][a-z0-9_-]{0,62}", value),
            "Логины и id должны содержать 1–63 символа a-z, 0-9, _ или - и начинаться с буквы или цифры")
    return value


def plan(config):
    require(set(config) == {"owner", "spaces"} and isinstance(config["spaces"], list)
            and config["spaces"], "Нужны owner и непустой массив spaces")
    owner = identifier(config["owner"])
    users = {owner: {}}
    ids, names = set(), set()
    total_gib = 0
    for space in config["spaces"]:
        require(set(space) <= {"id", "name", "gib", "members", "readers"},
                "Неизвестный параметр в spaces")
        key = identifier(space["id"])
        name = space["name"]
        require(isinstance(name, str) and name and name == name.strip() and
                len(name.encode()) <= 255 and not name.endswith(".") and
                not re.search(r'[\\/:*?"<>|\x00-\x1f]', name) and
                not re.match(r"^(con|prn|aux|nul|com\d|lpt\d)(\.|$)", name, re.I),
                f"{key}: недопустимое имя для Windows")
        require(name.casefold() not in {"web", "static", "api", "openapi", "_space", "space"},
                f"{key}: имя зарезервировано для маршрутов веб-интерфейса")
        require(name.casefold() not in names and key not in ids, "Повтор id или имени папки")
        names.add(name.casefold())
        ids.add(key)
        require(type(space["gib"]) is int and space["gib"] > 0,
                f"{key}: gib должно быть положительным целым")
        total_gib += space["gib"]
        require(total_gib << 30 < 2**63, f"{key}: сумма квот превышает лимит портала")
        users[owner][name] = WRITE
        for group, rights in (("members", WRITE), ("readers", READ)):
            group_users = space.get(group, [])
            require(isinstance(group_users, list), f"{key}: {group} должен быть массивом")
            for login in group_users:
                roles = users.setdefault(identifier(login), {})
                require(name not in roles, f"{key}: пользователь {login} уже указан")
                roles[name] = rights
    return users


class DirectOnly(HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


http = build_opener(ProxyHandler({}), DirectOnly())


def basic(user, password):
    return "Basic " + base64.b64encode(f"{user}:{password}".encode()).decode()


def request(method, url, auth, data=None, **headers):
    req = Request(url, data, {**headers, "Authorization": auth}, method=method)
    try:
        with http.open(req, timeout=25) as response:
            return response.status, response.read()
    except HTTPError as exc:
        with exc:
            return exc.code, exc.read(4096)


def api(auth, path, method="GET", body=None, optional=False):
    data = json.dumps(body).encode() if body is not None else None
    status, payload = request(method, API + path, auth, data, **{"Content-Type": "application/json"})
    if optional and status == 404:
        return None
    require(status in (200, 201), f"{method} {path}: HTTP {status}")
    return json.loads(payload)


def save_passwords(passwords):
    # Commit credentials before the create request, so a failed run can resume.
    with tempfile.NamedTemporaryFile("w", dir=PASSWORDS.parent, delete=False) as out:
        json.dump(passwords, out, indent=2)
        out.flush()
        os.fsync(out.fileno())
    os.replace(out.name, PASSWORDS)


def account(config, login, roles, current):
    filters = dict(current.get("filters") or {})
    options = set(filters.get("web_client") or [])
    if login == config["owner"]:
        options.discard("shares-disabled")
    else:
        options.add("shares-disabled")
    filters.update(web_client=sorted(options), default_shares_expiration=7)
    permissions = {"/": ["list"]}
    mounts = []
    for space in config["spaces"]:
        name = space["name"]
        if name in roles:
            permissions["/" + name] = roles[name]
            mounts.append({"name": space["id"], "virtual_path": "/" + name,
                           "quota_size": space["gib"] * 2**30, "quota_files": 0})
    # On PUT, omitting password keeps the existing hash, even after a password change.
    result = dict(current, username=login, description=MARK, status=int(bool(roles)),
                  home_dir=f"{DATA}/homes/{login}", permissions=permissions,
                  virtual_folders=mounts, filters=filters)
    result.pop("password", None)
    return result


def same_policy(old, new):
    def policy(user):
        filters = user.get("filters") or {}
        return (user.get("status"), filters.get("default_shares_expiration"),
                set(filters.get("web_client") or []),
                {k: set(v) for k, v in user["permissions"].items()},
                sorted((v["name"], v["virtual_path"], v.get("quota_size", 0),
                        v.get("quota_files", 0), v.get("subpath", ""))
                       for v in user.get("virtual_folders") or []))
    return policy(old) == policy(new)


def apply(config, users, passwords):
    password = Path("secrets/admin").read_text().rstrip("\r\n")
    auth = "Bearer " + api(basic(ADMIN, password), "/token")["access_token"]
    # Do not take over manually configured accounts or change their storage.
    managed = set()
    offset = 0
    while True:
        batch = api(auth, f"/users?limit=100&offset={offset}")
        for user in batch:
            login = user["username"]
            if user.get("description") == MARK:
                managed.add(identifier(login))
            else:
                require(login not in users, f"{login}: чужая учётная запись")
        if len(batch) < 100:
            break
        offset += len(batch)
    current = {}
    for login in sorted(managed | set(users)):
        old = api(auth, "/users/" + login, optional=True)
        if old is not None:
            require(old.get("description") == MARK and old["home_dir"] == f"{DATA}/homes/{login}"
                    and not old.get("groups") and not old.get("filesystem", {}).get("provider"),
                    f"{login}: проверьте настройки существующей учётной записи")
            current[login] = old

    for space in config["spaces"]:
        key = space["id"]
        path = f"{DATA}/spaces/{key}"
        existing = api(auth, "/folders/" + key, optional=True)
        if existing is None:
            api(auth, "/folders", "POST", {"name": key, "mapped_path": path, "description": MARK})
        else:
            require(existing.get("description") == MARK and existing.get("mapped_path") == path
                    and not existing.get("filesystem", {}).get("provider"),
                    f"{key}: занято другим хранилищем")

    # Disable removed users first, then update existing users and add newcomers.
    order = sorted(current.keys() - users.keys()) + sorted(users.keys() & current.keys())
    for login in order:
        old = current[login]
        new = account(config, login, users.get(login, {}), old)
        if not same_policy(old, new):
            api(auth, "/users/" + login + "?disconnect=1", "PUT", new)
            print(login, "обновлён" if new["status"] else "отключён")
        else:
            print(login, "без изменений")
    for login in sorted(users.keys() - current.keys()):
        new = account(config, login, users[login], {})
        passwords[login] = secrets.token_urlsafe(27)
        save_passwords(passwords)
        new["password"] = passwords[login]
        api(auth, "/users", "POST", new)
        print(login, "создан")
    api(auth, "/logout")


def verify(config, users, passwords, dav):
    root = dav.rstrip("/")
    url = urlsplit(root)
    require(root == DAV or (url.scheme == "https" and url.hostname and
                            not (url.username or url.query or url.fragment)),
            "Укажите адрес HTTPS своего WebDAV")
    owner = config["owner"]

    def call(login, method, path, accepted, data=None, **headers):
        auth = basic(login, passwords[login])
        code, result = request(method, root + quote(path), auth, data, **headers)
        require(code in accepted, f"{login}: {method} {path}: HTTP {code}, ожидалось {accepted}")
        return result

    def listing(login, path):
        data = call(login, "PROPFIND", path, (207,), Depth="1")
        children = set()
        for href in ET.fromstring(data).findall("{DAV:}response/{DAV:}href"):
            full = unquote(urlsplit(href.text).path).rstrip("/")
            if full and full != (url.path + path).rstrip("/"):
                children.add(full.rsplit("/", 1)[-1])
        return children

    # Web registrations have private passwords. Never ask members to disclose them.
    missing = users.keys() - passwords.keys()
    if missing:
        password = Path("secrets/admin").read_text().rstrip("\r\n")
        admin = "Bearer " + api(basic(ADMIN, password), "/token")["access_token"]
        try:
            for login in sorted(missing):
                current = api(admin, "/users/" + login)
                expected = account(config, login, users[login], {})
                require(current.get("description") == MARK and current.get("home_dir") == expected["home_dir"]
                        and not current.get("groups") and not current.get("filesystem", {}).get("provider")
                        and same_policy(current, expected), f"{login}: права не совпадают с access.json")
                print(login, "права проверены через API, WebDAV без личного пароля пропущен")
        finally:
            api(admin, "/logout")
    users = {login: roles for login, roles in users.items() if login in passwords}
    for login, roles in users.items():
        visible = listing(login, "/")
        require(visible == roles.keys(), f"{login}: корень {sorted(visible)} вместо {sorted(roles)}")
        print(login, "видит", ", ".join(sorted(visible)))

    if owner not in users:
        print("Нет начального пароля владельца. Тест записи через WebDAV пропущен.")
        return
    for space in config["spaces"]:
        name = space["name"]
        folder = "/" + name + "/space-check-" + secrets.token_hex(12)
        file = folder + "/проверка 1.txt"
        call(owner, "MKCOL", folder, (201,))
        try:
            content = secrets.token_bytes(32)
            call(owner, "PUT", file, (201, 204), content)
            for login, roles in users.items():
                if name not in roles:
                    call(login, "PROPFIND", folder, (403, 404), Depth="0")
                    call(login, "GET", file, (403, 404))
                    continue
                require(call(login, "GET", file, (200,)) == content, f"{login}: неверные данные")
                if roles[name] == READ:
                    call(login, "PUT", file, (403, 404, 405), b"forbidden")
                    continue
                content = secrets.token_bytes(32)
                call(login, "PUT", file, (201, 204), content)
                require(call(owner, "GET", file, (200,)) == content, f"{login}: запись не видна")
        finally:
            call(owner, "DELETE", file, (200, 204, 404))
            require(not listing(owner, folder + "/"), f"В {folder} есть чужие файлы, папка сохранена")
            call(owner, "DELETE", folder, (200, 204))
        print(name, "права и обмен проверены, тестовые данные удалены")


def check_root_state(conn, config):
    tables = {r[0] for r in conn.execute("SELECT name FROM sqlite_master WHERE type='table'")}
    for table in ("pending", "root_pending"):
        if table in tables:
            require(not conn.execute(f"SELECT 1 FROM {table} LIMIT 1").fetchone(),
                    "Завершите прерванную операцию в панели Space перед apply.")
    if "reserved_paths" in tables:
        reserved = {r[0] for r in conn.execute("SELECT name FROM reserved_paths")}
        require(all(f["name"].lower() not in reserved for f in config["spaces"]),
                "Прежнее имя папки зарезервировано для защиты старых передач.")
    if "root_archive" in tables:
        archived = {r[0] for r in conn.execute("SELECT id FROM root_archive")}
        require(all(f["id"] not in archived for f in config["spaces"]),
                "Папка в архиве. Восстановите её через панель Space.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=["create", "apply", "verify"])
    parser.add_argument("--dav", default=DAV, help="Адрес WebDAV для verify")
    args = parser.parse_args()
    with (nullcontext() if args.command == "verify" else writer_lock()):
        config = json.loads(Path("access.json").read_text(encoding="utf-8-sig"))
        users = plan(config)
        passwords = json.loads(PASSWORDS.read_text()) if PASSWORDS.exists() else {}
        if args.command == "verify":
            verify(config, users, passwords, args.dav)
        else:
            db = Path("secrets/invites.sqlite3")
            if db.exists():
                import sqlite3
                from contextlib import closing
                with closing(sqlite3.connect(db)) as conn:
                    check_root_state(conn, config)
            apply(config, users, passwords)


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, TypeError, OSError, ET.ParseError) as error:
        sys.exit(f"Ошибка: {error}")
