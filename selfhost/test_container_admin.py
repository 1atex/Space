"""Exercise the bundle's one-shot administrator without Docker or host credentials."""
import hashlib
import json
import os
from pathlib import Path
import sqlite3
import tempfile
import unittest
from unittest.mock import patch

import container_admin as admin


@unittest.skipUnless(os.name == "posix", "The administration image runs on Linux")
class BundleTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.addCleanup(os.chdir, Path.cwd())
        os.chdir(temp.name)
        self.root = Path.cwd()
        for change in (patch.dict(os.environ, SPACE_DOMAIN="test.example.org"),
                       patch.object(os, "chown"), patch.object(os, "fchown")):
            change.start()
            self.addCleanup(change.stop)
        self.new_volume("original")

    def new_volume(self, name):
        dest = self.root / name
        dest.mkdir()
        os.chdir(dest)
        admin.MARKER.touch()

    def test_setup_single_use(self):
        code = "aa" * 16
        self.assertEqual(admin.prepare(code), "created")
        data = json.loads(admin.SETUP.read_bytes())
        self.assertNotIn(code, admin.SETUP.read_text())
        self.assertEqual(data["sha256"], hashlib.sha256(code.encode()).hexdigest())
        self.assertEqual(admin.SETUP.stat().st_mode & 0o777, 0o600)
        self.assertEqual(admin.prepare("bb" * 16), "pending")
        self.assertEqual(data, json.loads(admin.SETUP.read_bytes()))
        self.assertEqual(admin.setup("cc" * 16, reset=True), "created")
        self.assertNotEqual(data, json.loads(admin.SETUP.read_bytes()))
        admin.COMPLETE.write_text("{}")
        self.assertEqual(admin.prepare("dd" * 16), "complete")
        with self.assertRaisesRegex(ValueError, "already completed"):
            admin.setup(code, reset=True)

    def test_missing_code_is_not_an_owner_reset(self):
        admin.prepare("aa" * 16)
        admin.SETUP.unlink()
        admin.READY.touch()
        with self.assertRaisesRegex(ValueError, "No pending"):
            admin.setup("bb" * 16)
        with self.assertRaisesRegex(ValueError, "No pending"):
            admin.setup("bb" * 16, reset=True)

    def test_verify_forgets_initial_password_and_preserves_live_policy(self):
        admin.prepare("aa" * 16)
        admin.access.PASSWORDS.write_text('{"owner":"temporary"}')
        with patch.object(admin.access, "apply") as apply, patch.object(admin.access, "verify") as verify:
            admin.verify()
            self.assertFalse(admin.access.PASSWORDS.exists())
            with patch.object(admin.access, "api", return_value={"access_token": "fixture"}):
                admin.verify()
            apply.assert_called_once()
            verify.assert_called_once()

    def test_archive_roundtrip_and_refusal_to_overwrite(self):
        admin.prepare("aa" * 16)
        admin.READY.touch()
        with sqlite3.connect("state/sftpgo.db") as db:
            db.execute("CREATE TABLE fixture (id INTEGER)")
        db.close()
        Path("storage/data/file").write_bytes(b"payload")
        with self.assertRaisesRegex(ValueError, "Invalid archive"):
            admin.snapshot("../escape.tar")
        admin.snapshot("test.tar")
        status = json.loads(Path("policy/local-backup.json").read_bytes())
        self.assertEqual(set(status), {"verified", "bytes"})
        self.assertEqual(status["bytes"], admin.archive_path("test.tar").stat().st_size)
        self.assertGreater(status["verified"], 0)
        with self.assertRaisesRegex(ValueError, "already exists"):
            admin.snapshot("test.tar")
        with self.assertRaisesRegex(ValueError, "empty data volume"):
            admin.restore("test.tar")
        source = admin.archive_path("test.tar").absolute()
        self.new_volume("recovered")
        os.link(source, admin.archive_path("test.tar"))
        admin.restore("test.tar")
        self.assertEqual(Path("storage/data/file").read_bytes(), b"payload")
        self.assertTrue(admin.bootstrap.ACCESS.is_symlink())
        self.assertEqual(admin.prepare("bb" * 16), "pending")
