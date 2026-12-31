"""Offline checks for Space. No Docker daemon or live service is required."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import bootstrap


class PolicyTests(unittest.TestCase):
    def setUp(self):
        old = Path.cwd()
        temp = tempfile.TemporaryDirectory(dir=old)
        self.addCleanup(temp.cleanup)
        self.addCleanup(os.chdir, old)
        os.chdir(temp.name)
        for override in (patch.object(bootstrap, "compose"),
                         patch.object(bootstrap.os, "chown", create=True),
                         patch.object(bootstrap, "OLD_CLIENT", Path("legacy.exe")),
                         patch.object(bootstrap.subprocess, "check_output", return_value=""),
                         patch.dict(os.environ, {})):
            override.start()
            self.addCleanup(override.stop)

    def test_new_and_existing(self):
        bootstrap.configure("drive.example.org")
        access = Path("access.json")
        self.assertTrue(access.is_symlink())
        self.assertEqual(access.resolve(), Path("policy/access.json").resolve())
        admin = Path("secrets/admin").read_bytes()
        self.assertGreater(len(admin), 32)
        Path("policy/secrets/invites.sqlite3").write_bytes(b"mock-db")
        Path("policy/next").write_text('{"owner":"user","spaces":[]}')
        os.replace("policy/next", "policy/access.json")
        bootstrap.configure("drive.example.org")
        self.assertEqual(json.loads(access.read_text())["owner"], "user")
        self.assertEqual(Path("secrets/admin").read_bytes(), admin)
        self.assertEqual(Path("secrets/invites.sqlite3").read_bytes(), b"mock-db")
        self.assertTrue(Path("secrets/membership.lock").is_file())
        self.assertFalse(Path("policy/secrets/users.json").exists())

    def test_reserved_names_rejected_before_startup(self):
        for name in ("Space", "_SPACE", "Api", "Web", "STATIC", "openapi"):
            with self.subTest(name=name):
                Path("access.json").write_text(json.dumps({"spaces": [{"name": name}]}))
                with self.assertRaisesRegex(SystemExit, name):
                    bootstrap.configure("drive.example.org")
                self.assertFalse(bootstrap.ADMIN.exists())

    def test_invalid_policy_identifies_file(self):
        for value in ("{", "{}", '{"spaces":[{"name":null}]}'):
            with self.subTest(value=value):
                Path("access.json").write_text(value)
                with self.assertRaisesRegex(SystemExit, "access.json"):
                    bootstrap.configure("drive.example.org")

    def test_migration(self):
        Path("secrets").mkdir()
        Path("secrets/admin").write_bytes(b"test-admin")
        Path("secrets/users.json").write_bytes(b"test-users")
        Path("secrets/invites.sqlite3").write_bytes(b"test-db")
        config = (bootstrap.TOOLS / "access.example.json").read_bytes()
        Path("access.json").write_bytes(config)
        bootstrap.configure("drive.example.org")
        bootstrap.configure("drive.example.org")
        self.assertEqual(Path("secrets/admin").read_bytes(), b"test-admin")
        self.assertEqual(Path("secrets/users.json").read_bytes(), b"test-users")
        self.assertEqual(Path("policy/secrets/invites.sqlite3").read_bytes(), b"test-db")
        self.assertEqual(Path("policy/access.json").read_bytes(), config)

    def test_spool_and_optional_download(self):
        bootstrap.prepare_transfers()
        self.assertTrue(Path("spool").is_dir())
        self.assertTrue(Path("downloads").is_dir())
        self.assertFalse(Path("downloads/Space.exe").exists())
        if os.name == "posix":
            self.assertEqual(Path("spool").stat().st_mode & 0o777, 0o700)
        bootstrap.os.chown.assert_any_call(Path("spool"), 65532, 65532, follow_symlinks=False)
        Path("spool/pending").write_bytes(b"partial upload")
        Path("legacy.exe").write_bytes(b"original")
        bootstrap.prepare_transfers()
        self.assertEqual(Path("downloads/Space.exe").read_bytes(), b"original")
        Path("downloads/Space.exe").write_bytes(b"replacement")
        bootstrap.prepare_transfers()
        self.assertEqual(Path("downloads/Space.exe").read_bytes(), b"replacement")
        self.assertEqual(Path("legacy.exe").read_bytes(), b"original")
        self.assertEqual(Path("spool/pending").read_bytes(), b"partial upload")

    def test_refuse_redirected_client(self):
        Path("downloads").mkdir()
        Path("downloads/Space.exe").symlink_to("elsewhere")
        with self.assertRaises(SystemExit):
            bootstrap.prepare_transfers()

    def test_interrupted_migration(self):
        Path("access.json").write_bytes((bootstrap.TOOLS / "access.example.json").read_bytes())
        Path("policy").mkdir()
        os.link("access.json", "policy/access.json")
        bootstrap.configure("drive.example.org")
        self.assertTrue(Path("access.json").is_symlink())

    def test_conflict_does_not_replace_data(self):
        Path("policy").mkdir()
        Path("access.json").write_text("first")
        Path("policy/access.json").write_text("second")
        with self.assertRaises(SystemExit):
            bootstrap.configure("drive.example.org")
        self.assertEqual(Path("access.json").read_text(), "first")
        self.assertEqual(Path("policy/access.json").read_text(), "second")

    def test_redirected_policy_refused(self):
        Path("access.json").symlink_to("another-file")
        with self.assertRaises(SystemExit):
            bootstrap.configure("drive.example.org")
        self.assertFalse(Path("another-file").exists())

    def test_active_database_not_migrated(self):
        Path("secrets").mkdir()
        Path("secrets/invites.sqlite3").write_bytes(b"old")
        Path("secrets/invites.sqlite3-wal").write_bytes(b"journal")
        with self.assertRaises(SystemExit):
            bootstrap.configure("drive.example.org")
        self.assertEqual(Path("secrets/invites.sqlite3").read_bytes(), b"old")


class ComposeTests(unittest.TestCase):
    @unittest.skipUnless(shutil.which("docker"), "Docker Compose CLI required")
    def test_service_isolation(self):
        cfg = json.loads(subprocess.check_output(
            ["docker", "compose", "config", "--format", "json"], cwd=bootstrap.HERE,
            env=dict(os.environ, SPACE_DOMAIN="drive.example.org")))
        services = cfg["services"]
        self.assertEqual(set(services), {"portal", "sftpgo", "caddy"})
        portal = services["portal"]
        self.assertEqual(Path(portal["build"]["context"]).resolve(), bootstrap.HERE.parent)
        self.assertEqual(portal["build"]["dockerfile"], "portal/Dockerfile")
        self.assertEqual(portal["working_dir"], "/policy")
        self.assertEqual(portal["user"], "65532:65532")
        self.assertTrue(portal["read_only"])
        self.assertFalse(portal.get("ports"))
        self.assertEqual(portal["environment"]["SPACE_API"], "http://sftpgo:8080/api/v2")
        self.assertEqual(portal["environment"]["DAV_ORIGIN"], "http://sftpgo:10080")
        mounts = {v["target"]: v for v in portal["volumes"]}
        self.assertEqual(set(mounts), {"/downloads", "/spool", "/policy",
                                       "/policy/secrets/admin", "/policy/secrets/membership.lock"})
        self.assertFalse(mounts["/spool"].get("read_only"))
        for key in ("/downloads", "/policy/secrets/admin"):
            self.assertTrue(mounts[key]["read_only"])
        ips = {k: v["networks"]["drive"]["ipv4_address"] for k, v in services.items()}
        self.assertEqual(len(set(ips.values())), len(ips))
        env = services["sftpgo"]["environment"]
        self.assertEqual(env["SFTPGO_WEBDAVD__BINDINGS__0__CLIENT_IP_PROXY_HEADER"], "X-Real-IP")
        self.assertEqual(set(env["SFTPGO_WEBDAVD__BINDINGS__0__PROXY_ALLOWED"].split(",")),
                         {ips["portal"] + "/32", ips["caddy"] + "/32"})
        self.assertTrue(all(p["host_ip"] == "127.0.0.1" for p in services["sftpgo"]["ports"]))
        self.assertEqual(portal["healthcheck"]["test"], ["CMD", "/space", "--health"])

    def test_proxy_order(self):
        routes = (bootstrap.HERE / "Caddyfile").read_text()
        self.assertIn("/_space/upload/*", routes)
        self.assertIn("@publicShare path /web/client/pubshares/* /static/*", routes)
        self.assertIn("@private path /web /web/*", routes)
        self.assertNotIn("sftpgo:10080", routes)
        self.assertEqual(routes.count("header_up Host {http.request.hostport}"), 2)
        self.assertEqual(routes.count("header_up X-Real-IP {remote_host}"), 2)
        self.assertNotIn("transfer:", routes)
        positions = [routes.index(x) for x in ("reverse_proxy @portal portal:8090",
                                               "reverse_proxy @publicShare sftpgo:8081",
                                               "respond @private 404", "reverse_proxy portal:8090")]
        self.assertEqual(positions, sorted(positions))


if __name__ == "__main__":
    unittest.main()
