package main

import (
	"testing"
	"time"
)

func TestMountConfirmationSeparateFromLogin(t *testing.T) {
	updateFixture(t)
	s := installations
	now := time.Now().Truncate(time.Millisecond)
	h := clientHeaders("0.16.0", 7)
	s.observe("newbie", h, now)
	check := func(want int64) {
		t.Helper()
		rows := s.versions(now.Add(time.Hour))["newbie"]
		if len(rows) != 1 || rows[0].MountedAt != want {
			t.Fatal(rows)
		}
	}
	check(0)
	h.Set("X-Space-Mounted", "unexpected")
	s.observe("newbie", h, now.Add(time.Second))
	check(0)
	mounted := now.Add(2 * time.Second)
	h.Set("X-Space-Mounted", "1")
	if s.observe("newbie", h, mounted) {
		t.Error("private mount confirmation woke drives")
	}
	check(mounted.UnixMilli())
	h.Del("X-Space-Mounted")
	s.observe("newbie", h, now.Add(11*time.Minute))
	check(mounted.UnixMilli())
}

func TestOwnerSeesSuccessfulJoinsOnly(t *testing.T) {
	memberFixtureStart(t)
	inv := memberTestInvite(t, 3)
	if _, err := memberTestJoin(inv["token"], "user1"); err != memberOccupied {
		t.Fatal(err)
	}
	if _, err := memberTestJoin(inv["token"], "newbie"); err != nil {
		t.Fatal(err)
	}
	view, err := people()
	if err != nil {
		t.Fatal(err)
	}
	rows := view["invites"].([]map[string]any)
	if len(rows) != 1 {
		t.Fatal(len(rows))
	}
	users, ok := rows[0]["accepted"].([]string)
	if !ok || len(users) != 1 || users[0] != "newbie" {
		t.Fatal(users)
	}
}
