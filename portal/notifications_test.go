package main

import (
	"encoding/json"
	"net/http/httptest"
	"strconv"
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

func TestReadyAfter(t *testing.T) {
	memberFixtureStart(t)
	j := historyFixture(t)
	oldDB, oldPolicies, oldAttempts := noticeDB, policies, attempts
	t.Cleanup(func() { noticeDB, policies, attempts = oldDB, oldPolicies, oldAttempts })
	policies = map[string]accountInfo{"user1": {expiry: time.Now().Add(time.Hour)}}
	attempts = map[string]counter{}
	if err := initNotices(j.db); err != nil {
		t.Fatal(err)
	}
	cfg, err := memberReadConfig()
	if err != nil {
		t.Fatal(err)
	}
	if err = refreshNoticeGrants(j.db, cfg); err != nil {
		t.Fatal(err)
	}
	read := func(after, cursor string, compact bool, status int) noticePage {
		t.Helper()
		r := httptest.NewRequest("GET", "/_space/api/notifications", nil)
		if compact {
			r.Header.Set("X-Space-Compact", "1")
		}
		if after != "" {
			r.Header.Set("X-Space-Ready-After", after)
		}
		r.Header.Set("X-Space-Language", "en")
		r.Header.Set("X-Space-Notice-Cursor", cursor)
		w := httptest.NewRecorder()
		if err := noticeAPI(w, r, credentials{u: "user1"}, nil); err != nil {
			fail(w, r, err)
		}
		if w.Code != status {
			t.Fatalf("status %d, wanted %d", w.Code, status)
		}
		var page noticePage
		if status == 200 {
			if err := json.Unmarshal(w.Body.Bytes(), &page); err != nil {
				t.Fatal(err)
			}
		} else if status == 204 && w.Body.Len() != 0 {
			t.Fatal("nonempty 204")
		}
		return page
	}
	initial := read("0", "0", true, 200)
	read("0", initial.Cursor, true, 204)
	read("-1", "0", true, 400)
	read("bad", "0", true, 400)
	add := func(kind int, user, scope, p string) int64 {
		t.Helper()
		res, err := j.db.Exec("INSERT INTO notices(at,kind,recipient,space,actor,title,detail,path) VALUES(?,?,?,?,'owner','Папка готова · owner','',?)", time.Now().UnixMilli(), kind, user, scope, p)
		if err != nil {
			t.Fatal(err)
		}
		id, err := res.LastInsertId()
		if err != nil {
			t.Fatal(err)
		}
		return id
	}
	add(readyNotice, "user1", "common", "/Общая/old")
	id := add(readyNotice, "user1", "common", "/Общая/Монтаж")
	top := read("0", initial.Cursor, true, 200)
	if top.Ready == nil || top.Ready.ID != id || len(top.Items) != 1 || *top.Ready != top.Items[0] {
		t.Fatal("missing top ready", top)
	}
	add(readyNotice, "user2", "common", "/Общая/other")
	add(readyNotice, "user1", "second", "/Участник 2/private")
	last := add(1, "", "common", "/Общая/new.txt")
	page := read("0", top.Cursor, true, 200)
	if page.Ready == nil || page.Ready.ID != id || page.Ready.Title != "Folder ready · owner" || page.Ready.Path != "/Общая/Монтаж" ||
		len(page.Items) != 1 || page.Items[0].ID != last || page.Unread != 3 || !page.More {
		t.Fatal("wrong summary", page)
	}
	read("0", page.Cursor, true, 204)
	if read("", "0", true, 200).Ready != nil || read("0", "0", false, 200).Ready != nil {
		t.Fatal("legacy or full inbox response changed")
	}
	next := read(strconv.FormatInt(id, 10), page.Cursor, true, 200)
	if next.Ready != nil || next.Cursor == page.Cursor {
		t.Fatal("reported the same ready item twice")
	}
	read(strconv.FormatInt(last, 10), next.Cursor, true, 204)
	if _, err = j.db.Exec("INSERT INTO notice_prefs(login,seen,muted) VALUES('user1',0,32)"); err != nil {
		t.Fatal(err)
	}
	if read("0", page.Cursor, true, 200).Ready != nil {
		t.Fatal("muted ready item")
	}
	if _, err = j.db.Exec("UPDATE notice_prefs SET muted=0,seen=? WHERE login='user1'", id); err != nil {
		t.Fatal(err)
	}
	if read("0", page.Cursor, true, 200).Ready != nil {
		t.Fatal("already read ready item")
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
	brief, e := readNoticePage(j.db, cfg, "alice", 1<<63-1, true, -1)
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
