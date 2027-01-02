import hashlib
import io
import json
from pathlib import Path
import tarfile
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

    source = "/data/spaces/abc/project"

    def node(self, rel="", kind="dir", size=0):
        name = self.source + ("/" + rel if rel else "")
        return dict(path=name, name=name.split("/")[-1], type=kind, size=size,
                    mtime="2026-03-01T04:30:01.123456789Z")

    def streams(self, rows, archive=()):
        def stream(*args, timeout):
            if args[0] == "ls":
                self.assertEqual(args, ("ls", "--json", "--recursive", self.snapshot, self.source))
                header = b'{"struct_type":"snapshot"}\n'
                return io.BytesIO(header + b"".join(json.dumps(r).encode() + b"\n" for r in rows))
            self.assertEqual(args, ("dump", "--archive", "tar", self.snapshot, self.source))
            data = io.BytesIO()
            with tarfile.open(fileobj=data, mode="w") as tar:
                for rel, kind, value in archive:
                    info = tarfile.TarInfo(self.source.lstrip("/") + "/" + rel)
                    info.type = kind
                    info.size = len(value)
                    tar.addfile(info, io.BytesIO(value))
            data.seek(0)
            return data
        self.v.stream = stream

    def tree(self, restore=False):
        with patch("vault_worker.shutil.disk_usage", return_value=SimpleNamespace(free=200 << 30)):
            return self.request("/Folder/project", "restore-tree" if restore else "tree")

    def tree_file(self, ext):
        return self.v.queue / (self.job + "." + ext)

    def test_tree_preview_and_pack(self):
        rows = [self.node(), self.node("empty"), self.node("sub"),
                self.node("sub/файл", "file", 3), self.node("zero", "file"), self.node("bar", "file", 4)]
        self.streams(rows, [("bar", tarfile.REGTYPE, b"data"), ("empty", tarfile.DIRTYPE, b""),
                            ("zero", tarfile.REGTYPE, b""), ("sub", tarfile.DIRTYPE, b""),
                            ("sub/файл", tarfile.REGTYPE, b"abc")])
        for restore in (False, True):
            out = self.tree(restore)
            self.assertEqual((out["rootId"], out["state"], out["files"], out["dirs"], out["size"]),
                             ("abc", "ready", 3, 2, 7))
            raw = self.tree_file("manifest").read_bytes()
            self.assertEqual(hashlib.sha256(raw).hexdigest(), out["manifestSha256"])
            records = [json.loads(line) for line in raw.splitlines()]
            self.assertEqual(len(records), 5)
            self.assertEqual(records[0]["path"], "/Folder/project/empty")
            self.assertEqual(records[2]["path"], "/Folder/project/sub/файл")
            self.assertEqual(records[2]["modified"], 1772339401123)
            self.assertEqual(self.tree_file("data").exists(), restore)
            if not restore:
                self.assertNotIn("offset", records[2])
                continue
            data = self.tree_file("data").read_bytes()
            self.assertEqual(data, b"dataabc")
            self.assertEqual(hashlib.sha256(data).hexdigest(), out["sha256"])
            for item in records[2:]:
                start = item["offset"]
                self.assertEqual(item["sha256"], hashlib.sha256(data[start:start+item["size"]]).hexdigest())
            self.assertFalse(self.tree_file("progress").exists())

    def test_empty_tree(self):
        self.streams([self.node()])
        out = self.tree(True)
        self.assertEqual(out["files"] + out["dirs"] + out["size"], 0)
        self.assertEqual(out["sha256"], hashlib.sha256(b"").hexdigest())
        self.assertEqual(self.tree_file("manifest").read_bytes(), b"")

    def test_unsafe_trees(self):
        for name in ("..", "CON.txt", ".space-upload", "x/y", "x\\y", "/x", "\u202ehidden", " ", "name."):
            with self.subTest(name=name), self.assertRaisesRegex(Problem, "tree_invalid"):
                self.streams([self.node(), self.node(name, "file")])
                self.tree()
        for nodes in ([self.node("symlink", "symlink")],
                      [self.node("a"), self.node("A", "file")],
                      [self.node("file", "file"), self.node("file/x", "file")],
                      [dict(self.node("x"), path="/data/spaces/other/x")]):
            with self.subTest(nodes=nodes), self.assertRaisesRegex(Problem, "tree_invalid"):
                self.streams([self.node(), *nodes])
                self.tree()
        with self.assertRaisesRegex(Problem, "missing"):
            self.v.perform(self.job, dict(job=self.job, path="/Folder/project", snapshot=self.snapshot,
                                          action="tree", rootId="other"))
        self.assertFalse(self.tree_file("manifest").exists())

    def test_rejects_mismatched_tar(self):
        entry = ("x", tarfile.REGTYPE, b"x")
        for archive in ([], [entry, entry], [("x", tarfile.LNKTYPE, b"")],
                        [("../x", tarfile.REGTYPE, b"x")], [("x", tarfile.SYMTYPE, b"")],
                        [("x", tarfile.REGTYPE, b"oversized")]):
            self.streams([self.node(), self.node("x", "file", 1)], archive)
            with self.subTest(archive=archive), self.assertRaises(Problem):
                self.tree(True)
            for ext in ("packing", "listing", "data", "manifest", "progress"):
                self.assertFalse(self.tree_file(ext).exists())

    def test_limits_and_preflight(self):
        self.streams([self.node(), self.node("x", "file", 64 << 30), self.node("y", "file", 1)])
        with self.assertRaisesRegex(Problem, "too_large"):
            self.tree()
        self.streams([self.node(), self.node("x", "file", 1)])
        with patch("vault_worker.MAX_MANIFEST", 24), self.assertRaisesRegex(Problem, "tree_many"):
            self.tree()
        with patch("vault_worker.shutil.disk_usage", return_value=SimpleNamespace(free=1 << 30)):
            with self.assertRaisesRegex(Problem, "no_space"):
                self.request("/Folder/project", "restore-tree")
        self.assertFalse(self.tree_file("data").exists())

    def test_policy_change_while_reading(self):
        self.streams([self.node(), self.node("file", "file", 1)], [("file", tarfile.REGTYPE, b"x")])
        initial = self.v.stream

        def reassign(*args, **kwargs):
            if args[0] == "dump":
                self.v.cfg.policy.write_text('{"spaces":[{"id":"other","name":"Folder"}]}')
            return initial(*args, **kwargs)

        self.v.stream = reassign
        job = dict(job=self.job, path="/Folder/project", rootId="abc", snapshot=self.snapshot, action="restore-tree")
        self.tree_file("run").write_text(json.dumps(job))
        with patch("vault_worker.shutil.disk_usage", return_value=SimpleNamespace(free=200 << 30)):
            self.v.handle(self.tree_file("run"))
        self.assertEqual(json.loads(self.tree_file("json").read_bytes()), {"state": "error", "error": "missing"})
        for ext in ("run", "data", "manifest", "packing", "listing", "progress"):
            self.assertFalse(self.tree_file(ext).exists())

    def test_large_tree(self):
        self.streams([self.node()] + [self.node(str(i), "file") for i in range(10001)])
        self.assertEqual(self.tree()["files"], 10001)

    def test_catalog(self):
        self.v.execute=lambda *a:json.dumps([dict(id=self.snapshot,paths=["/data"],time="2026-03-01T04:30:01Z",
                                                  summary=dict(total_files_processed=42,total_bytes_processed=99))]).encode()
        self.v.refresh()
        s=json.loads((self.v.queue/"status.json").read_text())
        self.assertEqual(s["lastSuccess"],timestamp("2026-03-01T04:30:01+00:00"))
        self.assertEqual(s["snapshots"][0]["files"],42)
        self.assertTrue(s["online"])
        self.assertTrue(s["tree"])

    def test_invalid_job(self):
        p=self.v.queue/(self.job+".run")
        p.write_text("{}")
        self.v.handle(p)
        self.assertFalse(p.exists())
        self.assertEqual(json.loads(p.with_suffix(".json").read_text())["state"],"error")
