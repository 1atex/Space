package main

import (
	"encoding/json"
	"net/http/httptest"
	"strings"
	"testing"
	"time"
)

func TestNoticeCursor(t *testing.T) {
	memberFixtureStart(t)
	j := historyFixture(t)
	oldDB, oldPolicies, oldAttempts := noticeDB, policies, attempts
	t.Cleanup(func() { noticeDB, policies, attempts = oldDB, oldPolicies, oldAttempts })
	policies = map[string]accountInfo{"user1": {expiry: time.Now().Add(time.Hour)}}
	attempts = map[string]counter{}
	if err := initNotices(j.db); err != nil {
		t.Fatal(err)
	}
	read := func(since string, compact bool, want int) noticePage {
		t.Helper()
		r := httptest.NewRequest("GET", "/_space/api/notifications", nil)
		if compact {
			r.Header.Set("X-Space-Compact", "1")
		}
		r.Header.Set("X-Space-Notice-Cursor", since)
		w := httptest.NewRecorder()
		if err := noticeAPI(w, r, credentials{u: "user1"}, nil); err != nil {
			t.Fatal(err)
		}
		if w.Code != want {
			t.Fatalf("status %d, want %d", w.Code, want)
		}
		var out noticePage
		if want == 204 {
			if w.Body.Len() != 0 {
				t.Fatal("unexpected response body")
			}
		} else if err := json.Unmarshal(w.Body.Bytes(), &out); err != nil {
			t.Fatal(err)
		}
		return out
	}
	first := read("0", true, 200)
	if len(first.Cursor) != 64 {
		t.Fatal("missing cursor")
	}
	read(first.Cursor, true, 204)
	inboxNote("user1", "Downloaded", "one")
	inboxNote("user1", "Downloaded", "two")
	unread := read(first.Cursor, true, 200)
	if len(unread.Items) != 1 || unread.Unread != 2 || !unread.More {
		t.Fatal(unread)
	}
	read(unread.Cursor, true, 204)
	if old := read("", true, 200); old.Cursor != "" || len(old.Items) != 1 {
		t.Fatal("legacy tray")
	}
	if all := read(unread.Cursor, false, 200); len(all.Items) != 2 {
		t.Fatal("full inbox")
	}
	if _, err := j.db.Exec("INSERT INTO notice_prefs(login,seen,muted) VALUES('user1',?,0)", unread.Items[0].ID); err != nil {
		t.Fatal(err)
	}
	if seen := read(unread.Cursor, true, 200); seen.Unread != 0 || seen.Cursor == unread.Cursor {
		t.Fatal("stale read state")
	}
}

func TestPersistentNotices(t *testing.T) {
	j, fs := historySetup(t)
	_, h := updateFixture(t)
	old := noticeDB
	defer func() { noticeDB = old }()
	if e := initNotices(j.db); e != nil {
		t.Fatal(e)
	}
	cfg := &memberConfig{Owner: "fixture", Spaces: []memberSpace{{ID: "fixture-id", Name: "Общая"}}, users: map[string]memberGrants{"fixture": {"fixture-id": "write"}, "alice": {"fixture-id": "read"}, "bob": {"else": "read"}}}
	update := func() {
		if e := refreshNoticeGrants(j.db, cfg); e != nil {
			t.Fatal(e)
		}
	}
	update()
	const path = "/Общая/notice.txt"
	fs.files[path] = "old"
	r := httptest.NewRequest("PUT", path, strings.NewReader("new"))
	r.SetBasicAuth("fixture", "test")
	releaseRequest(t, h, r, 201)
	page := func(u string) noticePage {
		v, e := loadNotices(j.db, cfg, u, 1<<63-1)
		if e != nil {
			t.Fatal(e)
		}
		return v
	}
	if p := page("alice"); len(p.Items) != 1 || p.Items[0].Path != path || p.Unread != 1 {
		t.Fatal(p)
	}
	if len(page("bob").Items) != 0 || len(page("fixture").Items) != 0 {
		t.Fatal("access leak")
	}
	cfg.users["bob"]["fixture-id"] = "read"
	update()
	if p := page("bob"); len(p.Items) != 1 || p.Items[0].Kind != 2 {
		t.Fatal("prior notices exposed", p)
	}
	delete(cfg.users["bob"], "fixture-id")
	update()
	if len(page("bob").Items) != 0 {
		t.Fatal("revocation")
	}
	inboxNote("alice", "Скачано", "файл")
	if e := initNotices(j.db); e != nil {
		t.Fatal(e)
	}
	if page("alice").Unread != 2 {
		t.Fatal("lost after re-init")
	}
	brief, e := readNoticePage(j.db, cfg, "alice", 1<<63-1, true)
	if e != nil || len(brief.Items) != 1 || !brief.More || brief.Unread != 2 || brief.Items[0].ID != page("alice").Items[0].ID || len(page("alice").Items) != 2 {
		t.Fatal("incorrect tray summary or full inbox", brief, e)
	}
	if _, e := j.db.Exec("INSERT INTO notice_prefs(login,seen,muted) VALUES('alice',0,8)"); e != nil {
		t.Fatal(e)
	}
	if page("alice").Unread != 1 {
		t.Fatal("category mute")
	}
	noticeCleanup(time.Now().Add(31 * 24 * time.Hour))
	if len(page("alice").Items) != 0 {
		t.Fatal("expiry")
	}
}
