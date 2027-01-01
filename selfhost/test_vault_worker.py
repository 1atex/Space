import hashlib
import json
from pathlib import Path
from types import SimpleNamespace
import tempfile
import unittest
from unittest.mock import patch

from vault_worker import Vault, Problem, active_roots, parts, timestamp


class VaultTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        home = Path(folder.name)
        cfg = SimpleNamespace(queue=home, policy=home/"access.json", limit=0, interval=0,
                              storage="/data", verified=home/"checked", saved_policy="/settings/access.json",
                              host="primary", tag="hourly")
        self.v = Vault(cfg)
        self.job = "1" * 32
        self.snapshot = "b" * 64
        self.v.status["snapshots"] = [{"id": self.snapshot}]
        self.policy = {"spaces":[{"id":"abc","name":"Folder"}]}
        cfg.policy.write_text(json.dumps(self.policy))
        self.v.execute = lambda *a: json.dumps(self.policy).encode()
        self.v.listing = lambda *a: {"a.txt":dict(size=5, dir=False, modified=1)}

    def request(self, path, action="list"):
        return self.v.perform(self.job, dict(job=self.job, path=path, snapshot=self.snapshot, action=action))

    def test_isolation(self):
        for bad in ["../secret", "/x//hi", "/x/..", "/a/../q", "/x/.space-1.part", "/x/secret\\file"]:
            with self.assertRaises(Problem):
                parts(bad)
        self.assertFalse(active_roots({"spaces":[{"name":"Private","id":"ws_"+"0"*24+"_inbox"}]}))
        for path in ["/Unknown", "/Folder/../x", "/Folder"]:
            with self.assertRaises(Problem):
                self.request(path, "restore")
        self.v.status["snapshots"] = []
        with self.assertRaises(Problem):
            self.request("/")

    def test_name_reuse_and_rename(self):
        self.v.cfg.policy.write_text('{"spaces":[{"id":"new","name":"Folder"}]}')
        self.assertFalse(self.request("/")["items"])
        self.v.cfg.policy.write_text('{"spaces":[{"id":"abc","name":"New"}]}')
        self.assertEqual(self.request("/")["items"][0]["path"],"/New")
        self.assertEqual(self.request("/New")["items"][0]["path"],"/New/a.txt")

    def test_extract(self):
        digest=hashlib.sha256(b"hello").hexdigest()
        with patch.object(self.v, "extract", return_value=digest) as dump:
            out=self.request("/Folder/sub/a.txt", "restore")
            dump.assert_called_once_with(self.job,self.snapshot,"/data/spaces/abc/sub/a.txt",5)
        self.assertEqual((out["rootId"],out["sha256"],out["state"]),("abc",digest,"ready"))
        with self.assertRaises(Problem):
            self.v.extract(self.job,self.snapshot,"/something",65<<30)

    def test_catalog(self):
        self.v.execute=lambda *a:json.dumps([dict(id=self.snapshot,paths=["/data"],time="2026-03-01T04:30:01Z",
                                                  summary=dict(total_files_processed=42,total_bytes_processed=99))]).encode()
        self.v.refresh()
        s=json.loads((self.v.queue/"status.json").read_text())
        self.assertEqual(s["lastSuccess"],timestamp("2026-03-01T04:30:01+00:00"))
        self.assertEqual(s["snapshots"][0]["files"],42)
        self.assertTrue(s["online"])

    def test_invalid_job(self):
        p=self.v.queue/(self.job+".run")
        p.write_text("{}")
        self.v.handle(p)
        self.assertFalse(p.exists())
        self.assertEqual(json.loads(p.with_suffix(".json").read_text())["state"],"error")
