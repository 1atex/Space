"""Offline regression tests. No credentials, storage or network required."""
from contextlib import redirect_stdout
from copy import deepcopy
from io import StringIO
import sqlite3
import unittest
from unittest.mock import patch

import access


class AccessTests(unittest.TestCase):
    def setUp(self):
        self.shared = {"id": "common", "name": "Общая", "gib": 80, "members": ["editor", "friend"]}
        self.private = {"id": "private", "name": "Личная", "gib": 30, "members": ["friend"]}
        self.config = {"owner": "owner", "spaces": [self.shared, self.private]}
        self.folders = {}
        self.users = {}
        self.updates = []
        self.passwords = {}

    def test_archive_and_reserved_names_block_cli_reuse(self):
        db = sqlite3.connect(":memory:")
        self.addCleanup(db.close)
        access.check_root_state(db, self.config)
        for table, field, value in (("reserved_paths", "name", "общая"),
                                    ("root_archive", "id", "private"),
                                    ("root_pending", "plan", "{}")):
            db.execute(f"CREATE TABLE {table} ({field} TEXT)")
            db.execute(f"INSERT INTO {table} VALUES (?)", (value,))
            with self.assertRaises(ValueError):
                access.check_root_state(db, self.config)
            db.execute(f"DELETE FROM {table}")
            access.check_root_state(db, self.config)

    def service(self, auth, path, method="GET", body=None, optional=False):
        if path == "/token":
            return {"access_token": "fake"}
        if path == "/logout":
            return {}
        if path.startswith("/users?"):
            return list(self.users.values())
        collection, _, key = path.lstrip("/").partition("/")
        records = {"users": self.users, "folders": self.folders}[collection]
        if method == "POST":
            key = body["username" if collection == "users" else "name"]
            self.assertNotIn(key, records)
            records[key] = deepcopy(body)
            records[key].pop("password", None)
        elif method == "PUT":
            self.assertTrue(path.endswith("?disconnect=1"))
            self.assertNotIn("password", body)
            key = key.split("?")[0]
            self.assertIn(key, records)
            self.updates.append(key)
            records[key] = deepcopy(body)
        else:
            self.assertEqual(method, "GET")
            if not optional:
                self.assertIn(key, records)
            return deepcopy(records.get(key))

    def sync(self):
        with patch.object(access, "api", self.service), \
             patch.object(access.Path, "read_text", return_value="fake"), \
             patch.object(access, "save_passwords"), redirect_stdout(StringIO()):
            access.apply(self.config, access.plan(self.config), self.passwords)

    def test_change_to_readonly(self):
        self.sync()
        original = self.passwords.copy()
        self.shared["members"].remove("editor")
        self.shared["readers"] = ["editor"]
        self.sync()
        self.assertEqual(self.updates, ["editor"])
        self.assertEqual(self.passwords, original)
        editor = self.users["editor"]
        self.assertEqual(editor["permissions"], {"/": ["list"], "/Общая": ["list", "download"]})
        self.assertEqual([v["name"] for v in editor["virtual_folders"]], ["common"])
        self.assertIn("shares-disabled", editor["filters"]["web_client"])
        self.assertNotIn("shares-disabled", self.users["owner"]["filters"]["web_client"])
        self.assertEqual(self.users["owner"]["filters"]["default_shares_expiration"], 7)
        self.sync()
        self.assertEqual(self.updates, ["editor"])

    def test_revoke_one_then_all_then_restore(self):
        self.sync()
        saved = self.passwords.copy()
        self.private["members"].clear()
        self.sync()
        self.assertEqual(self.users["friend"]["status"], 1)
        self.assertNotIn("/Личная", self.users["friend"]["permissions"])
        self.shared["members"].remove("friend")
        self.sync()
        self.assertEqual(self.users["friend"]["status"], 0)
        self.assertEqual(self.users["friend"]["virtual_folders"], [])
        self.assertIn("private", self.folders)
        self.private["members"].append("friend")
        self.sync()
        self.assertEqual(self.users["friend"]["status"], 1)
        self.assertEqual(self.passwords, saved)
        self.assertEqual(self.updates, ["friend"] * 3)

    def test_reserved_names(self):
        for name in ("web", "STATIC", "api", "OpenAPI", "../web", "Общая", "CON.txt", "a\\b"):
            with self.subTest(name=name), self.assertRaises(ValueError):
                self.private["name"] = name
                access.plan(self.config)

    def test_conflicting_grants(self):
        self.shared["readers"] = ["editor"]
        with self.assertRaises(ValueError):
            access.plan(self.config)

    def test_quota_fits_portal_byte_counter(self):
        self.shared["gib"] = 2**33 - self.private["gib"] - 1
        access.plan(self.config)
        self.shared["gib"] += 1
        with self.assertRaisesRegex(ValueError, "сумма квот"):
            access.plan(self.config)


if __name__ == "__main__":
    unittest.main()
