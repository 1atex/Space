package main

import (
	"encoding/json"
	"net/http/httptest"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestGroupACL(t *testing.T) {
	m := memberFixtureStart(t)
	act := func(op string, d map[string]any) map[string]any {
		t.Helper()
		v, e := groupAction("owner", op, d)
		if e != nil {
			t.Fatal(op, e)
		}
		return v
	}
	check := func(user, key, want string) {
		t.Helper()
		cfg, e := memberReadConfig()
		if e != nil || cfg.users[user][key] != want {
			t.Fatal(user, key, want, e, cfg.users[user])
		}
	}
	d := map[string]any{"name": "Монтаж", "members": []string{"user1", "user2"}, "grants": memberGrants{"first": "read", "second": "write"}}
	if _, e := groupAction("user1", "group-save", d); e != memberDenied {
		t.Fatal("owner required", e)
	}
	m.fail = "folder"
	if _, e := groupAction("owner", "group-save", d); e == nil {
		t.Fatal("missing backend folder accepted")
	}
	m.fail = ""
	if list := act("groups", nil)["items"].(groupList); len(list) != 0 {
		t.Fatal("failed batch persisted")
	}
	m.folderGets = 0
	out := act("group-save", d)
	if m.folderGets != 3 {
		t.Fatal("metadata fetched repeatedly", m.folderGets)
	}
	check("user1", "second", "write")
	check("user1", "first", "write")
	check("user2", "first", "read")
	d["id"] = out["id"]
	d["rev"] = out["rev"]
	d["grants"] = memberGrants{"second": "read", "common": "read"}
	d["members"] = []string{"user1"}
	updated := act("group-save", d)
	check("user2", "first", "")
	check("user1", "second", "read")
	check("user1", "common", "write")
	if _, e := groupAction("owner", "group-delete", out); e != groupConflict {
		t.Fatal("stale revision", e)
	}
	extra := act("group-save", map[string]any{"name": "Архив", "members": []string{"user1"}, "grants": memberGrants{"second": "write"}})
	check("user1", "second", "write")
	act("group-delete", extra)
	check("user1", "second", "read")
	rev := func() string {
		v, e := people()
		if e != nil {
			t.Fatal(e)
		}
		for _, p := range v["members"].([]map[string]any) {
			if p["username"] == "user1" {
				return field(p, "groupRev")
			}
		}
		return ""
	}
	direct := map[string]any{"username": "user1", "grants": memberGrants{"second": "write", "common": "read"}}
	if _, e := membership("member", direct); e != groupConflict {
		t.Fatal("no revision", e)
	}
	direct["groupRev"] = rev()
	if _, e := membership("member", direct); e != nil {
		t.Fatal(e)
	}
	act("group-delete", updated)
	check("user1", "common", "read")
	check("user1", "second", "write")
	check("user1", "first", "")
	d = map[string]any{"name": "Восстановление", "members": []string{"user1", "user2"}, "grants": memberGrants{"first": "write"}}
	m.fail = "put"
	if _, e := groupAction("owner", "group-save", d); e == nil {
		t.Fatal("simulated failure ignored")
	}
	m.fail = ""
	groups := act("groups", nil)["items"].(groupList)
	if len(groups) != 1 {
		t.Fatal(groups)
	}
	check("user1", "first", "write")
	check("user2", "first", "write")
	if _, e := membership("member", map[string]any{"username": "user1", "disable": true, "grants": memberGrants{}}); e != nil {
		t.Fatal(e)
	}
	g := act("groups", nil)["items"].(groupList)[0]
	if len(g.Members) != 1 || g.Members[0] != "user2" {
		t.Fatal("disabled account still grouped")
	}
	act("group-delete", map[string]any{"id": g.ID, "rev": g.Rev})
	check("user1", "first", "")
	check("user2", "first", "")
}
func TestGroupValidation(t *testing.T) {
	memberFixtureStart(t)
	for _, members := range [][]string{{"user1", "missing"}, {"owner"}, {"user1", "user1"}} {
		if _, e := groupAction("owner", "group-save", map[string]any{"name": "Batch", "members": members, "grants": memberGrants{"second": "read"}}); e == nil {
			t.Fatal("invalid group accepted")
		}
	}
	cfg, e := memberReadConfig()
	if e != nil || cfg.users["user1"]["second"] != "" {
		t.Fatal("partial batch")
	}
}

func TestGroupDeviceAdmin(t *testing.T) {
	memberFixtureStart(t)
	updateFixture(t)
	old := devices
	defer func() {
		if devices.db != nil {
			devices.db.Close()
		}
		devices = old
	}()
	devices = &deviceStore{requests: map[string]deviceRequest{}, path: filepath.Join(t.TempDir(), "devices.sqlite3")}
	x, e := devices.run("device-start", nil, credentials{})
	if e != nil {
		t.Fatal(e)
	}
	q := x.(map[string]string)
	d := map[string]any{"id": q["id"], "code": q["code"], "proof": q["proof"]}
	if _, e = devices.run("device-approve", d, credentials{u: "user1", p: "fixture-private"}); e != nil {
		t.Fatal(e)
	}
	x, e = devices.run("device-poll", d, credentials{})
	if e != nil {
		t.Fatal(e)
	}
	secret := x.(map[string]string)["credential"]
	check := func(want bool) {
		r := httptest.NewRequest("GET", apiPrefix+"events", nil)
		r.Header = clientHeaders("0.12.0", 42)
		r.SetBasicAuth("user1", secret)
		if ok, _ := devices.resolve(r); ok != want {
			t.Fatal("authorization", ok)
		}
		if want {
			ref, _ := r.Context().Value(deviceContextKey{}).(string)
			if ref == "" {
				t.Fatal("missing verified credential reference")
			}
			installations.record("user1", r.Header, time.Now(), ref)
		}
	}
	check(true)
	if _, e = groupAction("user1", "group-devices", nil); e != memberDenied {
		t.Fatal("member saw owner's list")
	}
	items, e := groupAction("owner", "group-devices", nil)
	if e != nil {
		t.Fatal(e)
	}
	reports := items["reports"].([]deviceReport)
	if len(reports) != 1 || reports[0].ID != q["id"] || reports[0].Username != "user1" || reports[0].Version != "0.12.0" {
		t.Fatal("incorrect device report")
	}
	buf, _ := json.Marshal(items)
	if strings.Contains(string(buf), secret) || strings.Contains(string(buf), "fixture-private") || !strings.Contains(string(buf), "0.12.0") {
		t.Fatal("device disclosure or missing state")
	}
	d["username"] = "user2"
	if _, e = groupAction("owner", "group-revoke", d); e == nil {
		t.Fatal("mismatched login")
	}
	check(true)
	d["username"] = "user1"
	if _, e = groupAction("owner", "group-revoke", d); e != nil {
		t.Fatal(e)
	}
	check(false)
	if len(installations.versions(time.Now())["user1"]) != 0 {
		t.Fatal("retained revoked device report")
	}
}
