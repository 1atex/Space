package main

import (
	"encoding/json"
	"net/http/httptest"
	"testing"
	"time"
)

func TestEcoLiveCompatibility(t *testing.T) {
	memberFixtureStart(t)
	b := newLive()
	b.uploading("key", "user2", "/Общая/report", 10, 100)
	b.uploading("private", "user2", "/Участник 2/private", 3, 5)
	get := func(since string, eco bool) liveReply {
		t.Helper()
		r := httptest.NewRequest("GET", "/_space/api/events?live=1&since="+since, nil)
		if eco {
			r.Header.Set("X-Space-Eco", "1")
		}
		if since != "" {
			r.Header.Set("X-Space-Compact", "1")
		}
		w := httptest.NewRecorder()
		if err := b.serve(w, r, credentials{u: "user1"}); err != nil {
			t.Fatal(err)
		}
		var out liveReply
		if err := json.Unmarshal(w.Body.Bytes(), &out); err != nil {
			t.Fatal(err)
		}
		return out
	}
	old := get("", false)
	idle := get(old.Cursor, true)
	visible := get(idle.Cursor, false)
	if len(old.Active) != 1 || old.Active[0].Path != "/Общая/report" || len(idle.Active) != 0 || len(visible.Active) != 1 || old.Cursor != visible.Cursor || old.Policy != idle.Policy {
		t.Fatal("wrong progress after switching modes")
	}
}

func TestCompactLive(t *testing.T) {
	b := newLive()
	a := liveWatch{roots: scopeSet{"Team": true}}
	b.touch("alice", a.roots)
	r := httptest.NewRequest("GET", "/_space/api/events?live=1&since="+b.cursor(a), nil)
	if b.compactReply(r, a) {
		t.Fatal("old client requires the full snapshot")
	}
	r.Header.Set("X-Space-Compact", "1")
	if !b.compactReply(r, a) {
		t.Fatal("unchanged feed")
	}
	b.push("alice", "create", "/Team/demo.bin", "", 42)
	if b.compactReply(r, a) {
		t.Fatal("missed file event")
	}
	r = httptest.NewRequest("GET", "/_space/api/events?live=1&since="+b.cursor(a), nil)
	r.Header.Set("X-Space-Compact", "1")
	b.expire(time.Now().Add(2 * time.Minute))
	if b.compactReply(r, a) {
		t.Fatal("missed expiry")
	}
}

func TestLiveIsolation(t *testing.T) {
	b := newLive()
	a, c := liveWatch{roots: scopeSet{"Team": true}}, liveWatch{roots: scopeSet{"Private": true}}
	b.touch("alice", a.roots)
	b.touch("bob", c.roots)
	private := make(chan struct{})
	b.waiting[private] = c
	for i := 0; i < 100; i++ {
		b.waiting[make(chan struct{})] = a
	}
	b.push("alice", "create", "/Team/a", "", 12)
	if len(b.waiting) != 1 || b.waiting[private].roots == nil {
		t.Fatal("fanout")
	}
	b.push("bob", "create", "/Private/file", "", 1)
	b.push("bob", "move", "/Private/file", "/Team/file", 1)
	b.uploading("p", "bob", "/Private/new", 5, 15)
	b.uploading("t", "alice", "/Team/new", 4, 15)
	x := b.snapshot(a)
	if len(x.Items) != 1 || x.Items[0].Path != "/Team/a" || len(x.Active) != 1 || x.Active[0].Done != 4 || len(x.Online) != 1 || x.Online[0] != "alice" {
		t.Fatal(x)
	}
	b.uploading("t", "alice", "/Team/new", -1, 15)
	if len(b.snapshot(a).Active) != 0 {
		t.Fatal("stale upload")
	}
	b.expire(time.Now().Add(2 * time.Minute))
	if len(b.seen) != 0 || len(b.uploads) != 0 {
		t.Fatal("stale presence")
	}
	b.policyChanged()
	if x.Policy == b.policy || x.Cursor == b.cursor(a) {
		t.Fatal("stale policy")
	}
}

func TestEcoLive(t *testing.T) {
	b := newLive()
	roots := scopeSet{"Team": true}
	b.touch("alice", roots)
	full, eco := liveWatch{roots: roots}, liveWatch{roots: roots, eco: true}
	before := b.snapshot(eco)
	active, idle := make(chan struct{}), make(chan struct{})
	b.waiting[active], b.waiting[idle] = full, eco
	for i := int64(1); i <= 100; i++ {
		b.uploading("key", "bob", "/Team/report", i, 100)
		v := b.uploads["key"]
		v.At -= 2000
		b.uploads["key"] = v
	}
	select {
	case <-active:
	default:
		t.Fatal("foreground missed progress")
	}
	select {
	case <-idle:
		t.Fatal("progress woke idle poll")
	default:
	}
	current := b.snapshot(eco)
	if before.Cursor != current.Cursor || len(current.Active) != 0 || len(current.Online) != 1 {
		t.Fatal(current)
	}
	if x := b.snapshot(full); x.Cursor == current.Cursor || len(x.Active) != 1 || x.Active[0].Done != 100 {
		t.Fatal("resuming the dashboard must show current progress")
	}
	b.uploading("key", "bob", "/Team/report", -1, 100)
	b.push("bob", "create", "/Private/separate", "", 10)
	if b.cursor(eco) != current.Cursor {
		t.Fatal("unrelated change")
	}
	b.push("bob", "create", "/Team/report", "", 100)
	select {
	case <-idle:
	default:
		t.Fatal("idle poll missed commit")
	}
	current = b.snapshot(eco)
	if current.Cursor == before.Cursor || len(current.Items) != 1 || current.Items[0].Path != "/Team/report" {
		t.Fatal(current)
	}
	if err := b.setEditors(editKey{"bob", "device"}, []string{"/Team/report"}, b.policy, time.Now()); err != nil {
		t.Fatal(err)
	}
	if x := b.snapshot(eco); x.Cursor == current.Cursor || len(x.Editing) != 1 || x.Cursor != b.cursor(full) {
		t.Fatal("editor missing or redundant snapshot on a quiet mode change")
	}
	revoke := make(chan struct{})
	b.waiting[revoke] = eco
	b.policyChanged()
	select {
	case <-revoke:
	default:
		t.Fatal("idle poll missed policy change")
	}
	if b.cursor(eco) == current.Cursor || b.policy == current.Policy {
		t.Fatal("stale policy")
	}
}

func TestLiveHistoryWrap(t *testing.T) {
	b := newLive()
	for i := 1; i <= 2*liveHistory+3; i++ {
		path := "/Team/report"
		if i%2 == 0 {
			path = "/Private/report"
		}
		b.push("alice", "replace", path, "", int64(i))
	}
	for _, eco := range []bool{false, true} {
		page := b.snapshot(liveWatch{roots: scopeSet{"Team": true}, eco: eco})
		if len(page.Items) != livePage {
			t.Fatal("short history")
		}
		for i, item := range page.Items {
			if item.Seq != b.seq-2*int64(i) || item.Total != item.Seq || item.Path != "/Team/report" {
				t.Fatal(item)
			}
		}
	}
}
