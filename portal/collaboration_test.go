package main

import (
	"net/http/httptest"
	"strings"
	"testing"
	"time"
)

func TestEditSessions(t *testing.T) {
	b := newLive()
	now := time.Now()
	p := b.policy
	k := editKey{"alice", "a"}
	if e := b.setEditors(k, []string{"/Shared/video.mp4", "/Private/a"}, p, now); e != nil {
		t.Fatal(e)
	}
	s := liveWatch{roots: scopeSet{"Shared": true}}
	x := b.snapshot(s)
	if len(x.Editing) != 1 || x.Editing[0].Path != "/Shared/video.mp4" || x.Editing[0].User != "alice" {
		t.Fatal(x)
	}
	if e := b.setEditors(k, []string{"/Shared/video.mp4", "/Private/a"}, p, now.Add(time.Second)); e != nil || x.Cursor != b.cursor(s) {
		t.Fatal("heartbeat caused wake")
	}
	b.setEditors(editKey{"alice", "b"}, []string{"/Shared/b"}, p, now)
	b.setEditors(k, nil, p, now)
	if len(b.snapshot(s).Editing) != 1 {
		t.Fatal("lost other device")
	}
	b.expire(now.Add(time.Minute))
	if len(b.snapshot(s).Editing) != 0 {
		t.Fatal("expired session")
	}
	b.policyChanged()
	if e := b.setEditors(k, []string{"/Private/a"}, p, now); e == nil {
		t.Fatal("stale policy")
	}
}
func TestScopedVersions(t *testing.T) {
	j, fs := historySetup(t)
	_, h := updateFixture(t)
	const path = "/Общая/report.txt"
	fs.files[path] = "old"
	r := httptest.NewRequest("PUT", path, strings.NewReader("new"))
	c := credentials{u: "fixture", p: "test"}
	r.SetBasicAuth(c.u, c.p)
	releaseRequest(t, h, r, 201)
	v, e := j.versions(c.u, path)
	if e != nil || len(v) != 1 || v[0].User != c.u {
		t.Fatal(v, e)
	}
	if _, e = j.recoverFile(r, c, "/Общая/other.txt", v[0].ID); e == nil {
		t.Fatal("wrong file")
	}
	out, e := j.recoverFile(r, c, path, v[0].ID)
	if e != nil || out == path || fs.files[out] != "old" || fs.files[path] != "new" {
		t.Fatal(out, e, fs.files)
	}
	if again, e := j.versions(c.u, path); e != nil || len(again) != 1 {
		t.Fatal("consumed shared history")
	}
	j.space = func(u, p string) (string, error) { return "other", nil }
	if leaked, e := j.versions(c.u, path); e != nil || len(leaked) != 0 {
		t.Fatal("another mount")
	}
	if _, e = j.recoverFile(r, c, path, v[0].ID); e == nil {
		t.Fatal("another mount restored")
	}
}
