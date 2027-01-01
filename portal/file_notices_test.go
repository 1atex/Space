package main

import (
	"testing"
	"time"
)

func TestFileNoticePreferencesAndBursts(t *testing.T) {
	memberFixtureStart(t)
	j := historyFixture(t)
	old := noticeDB
	t.Cleanup(func() { noticeDB = old })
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
	page := func(login string) noticePage {
		t.Helper()
		p, e := loadNotices(j.db, cfg, login, 1<<63-1)
		if e != nil {
			t.Fatal(e)
		}
		return p
	}
	prefs := func(mask int, modern bool) {
		t.Helper()
		if e := saveNoticePrefs("user1", mask, modern); e != nil {
			t.Fatal(e)
		}
	}
	now := time.Now().Add(-3 * time.Minute).UnixMilli()
	upload := func(offset int64, author, name string) {
		t.Helper()
		_, e := j.db.Exec("INSERT INTO events(at,expires,username,action,path,dest,space,dir,size,archive,digest,bytes,pending) VALUES(?,0,?,'create',?,'','common',0,1,'','',0,1)", now+offset, author, "/Общая/"+name)
		if e != nil {
			t.Fatal(e)
		}
		if _, e = j.db.Exec("UPDATE events SET pending=0 WHERE pending=1"); e != nil {
			t.Fatal(e)
		}
	}
	direct := func(offset int64, name string) {
		t.Helper()
		if _, e := j.db.Exec("INSERT INTO notices(at,kind,recipient,space,actor,title,detail,path) VALUES(?,64,'user1','common','owner','file','',?)", now+offset, "/Общая/"+name); e != nil {
			t.Fatal(e)
		}
	}
	upload(0, "owner", "old")
	if p := page("user1"); !p.FilePrefs || p.Muted != fileFeed || p.Unread != 0 {
		t.Fatal("default opt-in", p)
	}
	prefs(0, true)
	if p := page("user1"); p.Unread != 0 {
		t.Fatal("opt-in replayed old events", p)
	}
	upload(31000, "owner", "one")
	upload(32000, "owner", "two")
	upload(33000, "owner", ".space-upload.part")
	upload(34000, "user1", "own")
	if p := page("user1"); p.Unread != 1 || len(p.Items) != 1 || p.Items[0].Detail != "one · +1" || p.Items[0].Actor != "owner" {
		t.Fatal("upload batch", p)
	}
	direct(35000, "one")
	if p := page("user1"); p.Unread != 1 || len(p.Items) != 1 || p.Items[0].Kind != fileDirect {
		t.Fatal("duplicate direct and feed", p)
	}
	if p := page("user2"); p.Unread != 0 {
		t.Fatal("personal notice leaked", p)
	}
	upload(63000, "owner", "next")
	if p := page("user1"); p.Unread != 2 || p.Items[0].Kind != fileFeed {
		t.Fatal("new burst", p)
	}
	prefs(63, false)
	direct(64000, "silent")
	if p := page("user1"); p.Muted != 255 || p.Unread != 0 || len(p.Items) != 0 {
		t.Fatal("legacy mute all", p)
	}
	prefs(fileFeed, true)
	prefs(0, false)
	if p := page("user1"); p.Muted != fileFeed || p.Unread != 0 {
		t.Fatal("legacy save or muted replay", p)
	}
	direct(65000, "mine")
	inboxNote("user1", "other", "later")
	brief, e := readNoticeSummary(j.db, cfg, "user1", 1<<63-1, true, -1, 0)
	if e != nil || brief.File == nil || brief.File.Kind != fileDirect || brief.File.Detail != "mine" || brief.Items[0].ID <= brief.File.ID {
		t.Fatal("personal alert hidden by later event", brief, e)
	}
	prefs(255, true)
	if p := page("user1"); p.Unread != 0 || len(p.Items) != 0 {
		t.Fatal("mute all", p)
	}
}
