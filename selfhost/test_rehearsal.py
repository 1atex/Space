from contextlib import closing
import os
from pathlib import Path
import sqlite3
import tempfile
import unittest
from unittest.mock import patch

import backup


class RehearsalTests(unittest.TestCase):
    def setUp(self):
        private = tempfile.TemporaryDirectory()
        self.addCleanup(private.cleanup)
        self.root = Path(private.name).resolve()
        self.target = self.root / "private"
        self.copy = self.root / "snapshot.tar"
        self.src = {name: self.root / name for name in backup.ROOTS}
        for name, path in self.src.items():
            if name != ".env":
                path.mkdir()
        self.src[".env"].write_text("SPACE_DOMAIN=example.test\n")
        (self.src["secrets"] / "admin").write_bytes(b"fixture")
        (self.src["policy"] / "access.json").write_text(
            '{"owner":"owner","spaces":[{"id":"art","name":"Art","gib":2,"members":["sam"]}]}')
        (self.src["storage"] / "customer.sqlite3").write_bytes(b"user file, not a Space database")
        for location in ("state/sftpgo.db", "policy/secrets/invites.sqlite3", "spool/history/history.sqlite3",
                         "spool/send/index.sqlite3", "spool/delivery/index.sqlite3", "policy/secrets/mfa.sqlite3"):
            path = self.root / location
            path.parent.mkdir(parents=True, exist_ok=True)
            with closing(sqlite3.connect(path)) as db:
                db.execute("CREATE TABLE sample(id INTEGER PRIMARY KEY)")
        (self.src["policy"] / "secrets/mfa.key").write_bytes(b"x" * 32)

    def write(self):
        with self.copy.open("wb") as file:
            backup.write_archive(file, self.src)
        return backup.read_archive(self.copy)

    def test_round_trip_without_docker(self):
        stats = self.write()
        with patch.object(backup, "docker", side_effect=AssertionError("unexpected Docker call")):
            self.assertEqual(backup.rehearse(self.copy, self.target, stats[1]), (stats, 6))
            self.assertEqual(backup.rehearse(self.copy, self.target), (stats, 6))
        self.assertEqual(list(self.target.iterdir()), [])
        self.assertEqual(stats, backup.read_archive(self.copy))

    def test_rejects_nonempty_directory(self):
        self.write()
        self.target.mkdir(mode=0o700)
        sentinel = self.target / "existing"
        sentinel.write_bytes(b"keep")
        with self.assertRaisesRegex(ValueError, "empty"):
            backup.rehearse(self.copy, self.target)
        self.assertEqual(sentinel.read_bytes(), b"keep")
        self.assertEqual(list(self.target.iterdir()), [sentinel])

    @unittest.skipUnless(os.name == "posix", "POSIX permissions")
    def test_rejects_public_or_linked_destination(self):
        self.write()
        self.target.mkdir()
        self.target.chmod(0o755)
        with self.assertRaisesRegex(ValueError, "private"):
            backup.rehearse(self.copy, self.target)
        link = self.root / "link"
        link.symlink_to(self.target)
        with self.assertRaisesRegex(ValueError, "links"):
            backup.rehearse(self.copy, link / "inside")
        self.assertEqual(list(self.target.iterdir()), [])

    def test_unexpected_digest_before_extraction(self):
        self.write()
        with self.assertRaisesRegex(ValueError, "digest"):
            backup.rehearse(self.copy, self.target, "0" * 64)
        self.assertFalse(self.target.exists())

    def test_disk_corruption(self):
        self.write()
        copy = backup.shutil.copyfileobj

        def faulty(source, destination, length):
            copy(source, destination, length)
            destination.write(b"more")

        with patch.object(backup.shutil, "copyfileobj", side_effect=faulty):
            with self.assertRaisesRegex(ValueError, "Checksum"):
                backup.rehearse(self.copy, self.target)
        self.assertEqual(list(self.target.iterdir()), [])

    def test_bad_sqlite_despite_valid_digest(self):
        database = self.src["policy"] / "secrets/invites.sqlite3"
        for data in (b"", b"corrupted"):
            database.write_bytes(data)
            self.write()
            with self.assertRaisesRegex(ValueError, "SQLite"):
                backup.rehearse(self.copy, self.target)
            self.assertEqual(list(self.target.iterdir()), [])

    def test_orphan_reference(self):
        with closing(sqlite3.connect(self.src["state"] / "sftpgo.db")) as db:
            db.execute("PRAGMA foreign_keys=OFF")
            db.execute("CREATE TABLE child(ref INTEGER REFERENCES sample(id))")
            db.execute("INSERT INTO child VALUES(7)")
            db.commit()
        self.write()
        with self.assertRaisesRegex(ValueError, "SQLite"):
            backup.rehearse(self.copy, self.target)
        self.assertEqual(list(self.target.iterdir()), [])

    def test_bad_access(self):
        (self.src["policy"] / "access.json").write_text('{"spaces":[]}')
        self.write()
        with self.assertRaisesRegex(ValueError, "policy/access.json"):
            backup.rehearse(self.copy, self.target)
        self.assertEqual(list(self.target.iterdir()), [])

    def test_conflicting_archived_folder(self):
        with closing(sqlite3.connect(self.src["policy"] / "secrets/invites.sqlite3")) as db:
            db.execute("CREATE TABLE root_archive(id TEXT PRIMARY KEY)")
            db.execute("INSERT INTO root_archive VALUES('art')")
            db.commit()
        self.write()
        with self.assertRaisesRegex(ValueError, "архиве"):
            backup.rehearse(self.copy, self.target)
        self.assertEqual(list(self.target.iterdir()), [])

    def test_missing_database_with_orphan_wal(self):
        (self.src["policy"] / "secrets/clients.sqlite3-wal").write_bytes(b"fixture")
        self.write()
        with self.assertRaisesRegex(ValueError, "Missing SQLite"):
            backup.rehearse(self.copy, self.target)
        self.assertEqual(list(self.target.iterdir()), [])
