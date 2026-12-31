import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch
import tarfile
import backup


class BackupTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.sources = self.layout("sources", True)
        self.target = self.layout("restored", False)
        self.copy = self.root / "test.tar"
        for name in ("policy/access.json", "state/sftpgo.db", "secrets/admin", "policy/secrets/mfa.key",
                     "policy/secrets/mfa.sqlite3", "storage/data/Команда/Архив.zip", "spool/send/test.data"):
            path = self.root / "sources" / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(b"fixture bytes")
        self.sources[".env"].write_text("SPACE_DOMAIN=example.test\n")

    def layout(self, name, full):
        parent = self.root / name
        parent.mkdir()
        roots = {k: parent / k for k in backup.ROOTS}
        for key, path in roots.items():
            if key in backup.VOLUMES or full and key != ".env":
                path.mkdir()
        return roots

    def write(self):
        with self.copy.open("xb") as f:
            backup.write_archive(f, self.sources)

    def test_round_trip(self):
        self.write()
        checked = backup.read_archive(self.copy)
        self.assertEqual(checked, backup.read_archive(self.copy, self.target, False))
        for file in (self.root / "sources").rglob("*"):
            if file.is_file():
                recovered = self.root / "restored" / file.relative_to(self.root / "sources")
                self.assertEqual(file.read_bytes(), recovered.read_bytes())
        with self.assertRaises((ValueError, FileExistsError)):
            backup.read_archive(self.copy, self.target, False)

    def test_corruption(self):
        self.write()
        self.copy.write_bytes(self.copy.read_bytes().replace(b"fixture bytes", b"fixture BYTE!", 1))
        with self.assertRaisesRegex(ValueError, "Checksum"):
            backup.read_archive(self.copy)

    def test_missing_factor_key(self):
        (self.sources["policy"] / "secrets/mfa.key").unlink()
        self.write()
        with self.assertRaisesRegex(ValueError, "MFA"):
            backup.read_archive(self.copy)

    def test_database_must_be_a_file(self):
        db = self.sources["state"] / "sftpgo.db"
        db.unlink()
        db.mkdir()
        self.write()
        with self.assertRaisesRegex(ValueError, "sftpgo.db"):
            backup.read_archive(self.copy)

    def test_unmigrated_database_would_block_restore(self):
        (self.sources["secrets"] / "invites.sqlite3").write_bytes(b"legacy")
        self.write()
        with self.assertRaisesRegex(ValueError, "invites.sqlite3"):
            backup.read_archive(self.copy)

    def test_bad_path_or_link(self):
        for name, kind in [("storage/../x", tarfile.REGTYPE), ("storage/x", tarfile.SYMTYPE),
                           ("/etc/passwd", tarfile.REGTYPE), ("storage/x", tarfile.LNKTYPE)]:
            with tarfile.open(self.copy, "w") as tar:
                info = tarfile.TarInfo(name)
                info.type = kind
                tar.addfile(info)
            with self.assertRaises(ValueError):
                backup.read_archive(self.copy)

    def test_no_live_restore(self):
        self.write()
        with patch.object(backup, "docker", return_value="space-drive_state") as docker:
            with self.assertRaises(ValueError):
                backup.restore(self.copy)
            for args in docker.call_args_list:
                self.assertNotIn("create", args.args)
