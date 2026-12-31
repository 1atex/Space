package main

import (
	"fmt"
	"maps"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
)

func wsFixture(t *testing.T) *memberMock {
	t.Helper()
	m := memberFixtureStart(t)
	m.folders = map[string]map[string]any{}
	for _, id := range []string{"common", "first", "second"} {
		m.folders[id] = map[string]any{"name": id, "mapped_path": "/srv/sftpgo/data/spaces/" + id, "description": memberMark(), "used_quota_size": 99}
	}
	return m
}
func wsSetup(t *testing.T) string {
	t.Helper()
	data, err := membership("workspace-create", map[string]any{"name": "Съёмка", "readyGiB": 10, "inboxGiB": 8, "personalGiB": 3})
	if err != nil {
		t.Fatal(err)
	}
	id := data["id"].(string)
	inbox, err := workspaceInbox(id)
	if err != nil || inbox.GiB != 8 || inbox.Name != "Съёмка · Входящие" || inbox.ID != data["inboxId"] {
		t.Fatal(inbox, err)
	}
	return id
}
func wsInvite(t *testing.T, id string) map[string]any {
	t.Helper()
	result, err := membership("invite", map[string]any{"workspaceId": id, "limit": 40, "days": 7, "label": "Съёмка"})
	if err != nil {
		t.Fatal(err)
	}
	return result
}
func wsMember(id, name string, active bool) error {
	_, err := membership("workspace-member", map[string]any{"workspaceId": id, "username": name, "active": active})
	return err
}
func TestWorkspaceConcurrentGroup(t *testing.T) {
	m := wsFixture(t)
	id := wsSetup(t)
	inv := wsInvite(t, id)
	inspect, err := membership("inspect", inv)
	if err != nil || inspect["workspaceId"] != id || len(inspect["folders"].([]map[string]any)) != 2 {
		t.Fatal(inspect, err)
	}
	var success atomic.Int32
	var wg sync.WaitGroup
	for i := range 44 {
		wg.Go(func() {
			who := fmt.Sprintf("p%02d", i)
			data, e := memberTestJoin(inv["token"], who)
			if e == memberBadInvite {
				return
			}
			if e != nil {
				t.Errorf("%s %v", who, e)
				return
			}
			success.Add(1)
			f := data["folders"].([]map[string]any)
			if len(f) != 2 || f[0]["workspaceName"] != "Съёмка" || f[0]["kind"] != "ready" || f[0]["role"] != "read" || f[1]["workspaceId"] != id || f[1]["kind"] != "personal" || f[1]["personalUser"] != who || f[1]["role"] != "write" || f[1]["name"] != "Съёмка · "+who || data["capacityBytes"] != int64(13<<30) {
				t.Errorf("wrong participant mounts: %v", data)
			}
		})
	}
	wg.Wait()
	if success.Load() != 40 || len(m.folders) != 45 {
		t.Fatal(success.Load(), len(m.folders))
	}
	m.folderGets = 0
	owner, err := profile("owner")
	if err != nil || len(owner["folders"].([]map[string]any)) != 45 || m.folderLists != 1 || m.folderGets != 0 {
		t.Fatal(err, m.folderGets, m.folderLists)
	}
	all, err := membership("workspaces", nil)
	if err != nil || len(all["items"].([]workspace)[0].Members) != 40 {
		t.Fatal(err)
	}
	m.users["sdguest_1234"] = map[string]any{"username": "sdguest_1234", "status": 1, "description": "Space anonymous"}
	roster, err := people()
	if err != nil || len(roster["members"].([]map[string]any)) != 43 || roster["invites"].([]map[string]any)[0]["workspaceId"] != id {
		t.Fatal(err)
	}
}
func TestWorkspaceMembershipAndIsolation(t *testing.T) {
	m := wsFixture(t)
	id := wsSetup(t)
	ready := "ws_" + id + "_ready"
	inbox := "ws_" + id + "_inbox"
	person := workspacePersonal(id, "user1")
	if err := wsMember(id, "user1", true); err != nil {
		t.Fatal(err)
	}
	if err := wsMember(id, "user1", true); err != nil {
		t.Fatal(err)
	}
	for _, key := range []string{ready, inbox, person} {
		for _, operation := range []string{"member", "invite"} {
			if _, err := membership(operation, map[string]any{"username": "user2", "label": "test", "limit": 40, "days": 7, "grants": map[string]string{key: "write"}}); err != memberBadGrants {
				t.Fatal(key, operation, err)
			}
		}
	}
	if _, err := membership("member", map[string]any{"username": "user1", "grants": memberGrants{"common": "read"}}); err != nil {
		t.Fatal(err)
	}
	cfg, err := memberReadConfig()
	if err != nil || !maps.Equal(cfg.users["user1"], memberGrants{"common": "read", ready: "read", person: "write"}) {
		t.Fatal(cfg, err)
	}
	if err := wsMember(id, "user1", false); err != nil {
		t.Fatal(err)
	}
	cfg, err = memberReadConfig()
	if err != nil || !maps.Equal(cfg.users["user1"], memberGrants{"common": "read"}) || cfg.users["owner"][person] != "write" {
		t.Fatal(cfg, err)
	}
	if err := wsMember(id, "user1", true); err != nil {
		t.Fatal(err)
	}
	if _, err := membership("member", map[string]any{"username": "user1", "disable": true, "grants": memberGrants{}}); err != nil {
		t.Fatal(err)
	}
	if _, err = profile("user1"); err != memberDenied {
		t.Fatal(err)
	}
	if err = wsMember(id, "user1", true); err != nil {
		t.Fatal(err)
	}
	if err = wsMember(id, "user1", false); err != nil {
		t.Fatal(err)
	}
	m.users["user1"]["id"] = 8888
	if err = wsMember(id, "user1", true); err != memberMismatch {
		t.Fatal(err)
	}
}
func TestWorkspaceDurableRecovery(t *testing.T) {
	m := wsFixture(t)
	m.fail = "put"
	if _, err := membership("workspace-create", map[string]any{"name": "Съёмка", "readyGiB": 5, "inboxGiB": 4, "personalGiB": 2}); err != memberUnavailable {
		t.Fatal(err)
	}
	m.fail = ""
	owner, err := profile("owner")
	if err != nil || len(owner["folders"].([]map[string]any)) != 5 {
		t.Fatal(owner, err)
	}
	id := owner["folders"].([]map[string]any)[3]["workspaceId"].(string)
	inv := wsInvite(t, id)
	m.fail = "put"
	if _, err = memberTestJoin(inv["token"], "anna"); err != memberUnavailable {
		t.Fatal(err)
	}
	m.fail = ""
	if _, err = profile("owner"); err != nil {
		t.Fatal(err)
	}
	if _, err = profile("anna"); err != nil {
		t.Fatal(err)
	}
	m.fail = "before-folder"
	if _, err = memberTestJoin(inv["token"], "nick"); err != memberUnavailable {
		t.Fatal(err)
	}
	m.fail = "after-folder"
	info, err := membership("inspect", inv)
	if err != nil || info["remaining"] != 38 || m.posts != 2 {
		t.Fatal(info, err, m.posts)
	}
	if _, err = profile("nick"); err != nil {
		t.Fatal(err)
	}
}
func TestWorkspaceNames(t *testing.T) {
	wsFixture(t)
	id := wsSetup(t)
	for _, name := range []string{"съёмка", "оБЩАЯ", "nice · no", "a\\b", "/", "NUL", "..", "_space", ""} {
		if _, err := membership("workspace-create", map[string]any{"name": name, "readyGiB": 3, "inboxGiB": 5, "personalGiB": 2}); err != workspaceNameError {
			t.Fatal(name, err)
		}
	}
	if _, err := membership("workspace-create", map[string]any{"name": "Other", "readyGiB": 0, "inboxGiB": 5, "personalGiB": 2}); err != workspaceQuotaError {
		t.Fatal(err)
	}
	if err := wsMember(id, "owner", true); err != memberOwnerProtected {
		t.Fatal(err)
	}
	if err := wsMember(id, "outside", true); err != memberMissing {
		t.Fatal(err)
	}
	if _, err := workspaceInbox("invalid"); err != workspaceNotFound {
		t.Fatal(err)
	}
	cfg, err := memberReadConfig()
	if err != nil {
		t.Fatal(err)
	}
	cfg.Spaces[4].Readers = []string{"user1"}
	if cfg.plan() == nil {
		t.Fatal("inbox leak")
	}
}

func TestWorkspaceAccept(t *testing.T) {
	m := wsFixture(t)
	id := wsSetup(t)
	inv := wsInvite(t, id)
	accept := func(tok any, name string) (map[string]any, error) {
		return membership("workspace-accept", map[string]any{"token": tok, "username": name})
	}
	if _, err := accept(memberTestInvite(t, 2)["token"], "user1"); err != memberBadInvite {
		t.Fatal(err)
	}
	if _, err := accept(inv["token"], "outsider"); err != memberDenied {
		t.Fatal(err)
	}
	m.fail = "put"
	if _, err := accept(inv["token"], "user1"); err != memberUnavailable {
		t.Fatal(err)
	}
	m.fail = ""
	result, err := accept(inv["token"], "user1")
	if err != nil || result["already"] != true {
		t.Fatal(result, err)
	}
	who, err := profile("user1")
	if err != nil || len(who["folders"].([]map[string]any)) != 4 {
		t.Fatal(who, err)
	}
	result, err = accept(inv["token"], "user2")
	if err != nil || result["already"] != false {
		t.Fatal(result, err)
	}
	info, err := membership("inspect", inv)
	if err != nil || info["remaining"] != 38 {
		t.Fatal(info, err)
	}
	if err = wsMember(id, "user1", false); err != nil {
		t.Fatal(err)
	}
	if _, err = accept(inv["token"], "user1"); err == nil {
		t.Fatal("removed user regained access")
	}
	if _, err = membership("revoke", inv); err != nil {
		t.Fatal(err)
	}
	if _, err = accept(inv["token"], "user1"); err != memberBadInvite {
		t.Fatal("revoked invitation", err)
	}
}
func TestWorkspaceFullInviteRetry(t *testing.T) {
	wsFixture(t)
	id := wsSetup(t)
	inv, err := membership("invite", map[string]any{"workspaceId": id, "limit": 1, "days": 7, "label": "Съёмка"})
	if err != nil {
		t.Fatal(err)
	}
	inv["username"] = "user1"
	if _, err = membership("workspace-accept", inv); err != nil {
		t.Fatal(err)
	}
	if r, err := membership("workspace-accept", inv); err != nil || r["already"] != true {
		t.Fatal(r, err)
	}
	inv["username"] = "user2"
	if _, err = membership("workspace-accept", inv); err != memberBadInvite {
		t.Fatal(err)
	}
}
func TestWorkspaceNameBounds(t *testing.T) {
	wsFixture(t)
	w, err := membership("workspace-create", map[string]any{"name": strings.Repeat("界", 60), "readyGiB": 1, "inboxGiB": 1, "personalGiB": 1})
	if err != nil {
		t.Fatal(err)
	}
	inv := wsInvite(t, w["id"].(string))
	f, err := memberTestJoin(inv["token"], strings.Repeat("a", 63))
	if err != nil {
		t.Fatal(err)
	}
	p := f["folders"].([]map[string]any)[1]
	if len(p["name"].(string)) > 255 || len(p["id"].(string)) > 63 {
		t.Fatal(p)
	}
}
