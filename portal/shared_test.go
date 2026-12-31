package main

import (
	"fmt"
	"maps"
	"sync"
	"sync/atomic"
	"testing"
)

type sharedData = map[string]any

func sharedDo(t *testing.T, actor, op string, d sharedData) sharedData {
	t.Helper()
	v, e := sharedAction(actor, "shared"+op, d)
	if e != nil {
		t.Fatalf("%s %s: %v", actor, op, e)
	}
	return v
}
func sharedDeny(t *testing.T, actor, op string, d sharedData) {
	t.Helper()
	if _, e := sharedAction(actor, "shared"+op, d); e == nil {
		t.Fatalf("%s %s allowed", actor, op)
	}
}
func newSharedInvite(t *testing.T, actor, id, role string) sharedData {
	return sharedDo(t, actor, "-invite", sharedData{"folderId": id, "limit": 5, "days": 7, "role": role, "grants": memberGrants{"first": "write", "second": "write"}})
}
func readACL(t *testing.T, name string) memberGrants {
	t.Helper()
	cfg, e := memberReadConfig()
	if e != nil {
		t.Fatal(e)
	}
	return cfg.users[name]
}

func TestSharedDelegationAndIsolation(t *testing.T) {
	m := wsFixture(t)
	d := sharedData{"name": "Друзья", "gib": 5, "creator": "owner"}
	sharedDeny(t, "user1", "-create", d)
	sharedDeny(t, "user1", "-permit", sharedData{"username": "user1", "gib": 100})
	sharedDo(t, "owner", "-permit", sharedData{"username": "user1", "gib": 9})
	if got := sharedDo(t, "user1", "", nil); !got["canCreate"].(bool) || len(got["items"].([]sharedRoot)) != 0 {
		t.Fatal(got)
	}
	f := sharedDo(t, "user1", "-create", d)
	id := f["id"].(string)
	if m.folders[id] == nil || readACL(t, "owner")[id] != "write" || readACL(t, "user1")[id] != "write" || readACL(t, "user2")[id] != "" {
		t.Fatal("mount visibility")
	}
	sharedDeny(t, "user1", "-create", sharedData{"name": "Другой", "gib": 5})
	sharedDeny(t, "owner", "-create", sharedData{"name": "ДрУзЬя", "gib": 1})
	sharedDeny(t, "owner", "-create", sharedData{"name": "../dir", "gib": 1})
	sharedDeny(t, "user2", "-invite", sharedData{"folderId": id, "role": "write", "limit": 1, "days": 2})
	sharedDeny(t, "user1", "-invite", sharedData{"folderId": "common", "role": "read", "limit": 1, "days": 7})
	invite := newSharedInvite(t, "user1", id, "read")
	newUser, e := memberTestJoin(invite["token"], "fresh")
	if e != nil || len(newUser["folders"].([]sharedData)) != 1 || readACL(t, "fresh")[id] != "read" {
		t.Fatal(e, newUser)
	}
	sharedDo(t, "user2", "-accept", sharedData{"token": invite["token"], "username": "owner"})
	if got := readACL(t, "user2"); !maps.Equal(got, memberGrants{id: "read", "common": "write", "second": "write"}) {
		t.Fatal(got)
	}
	sharedDeny(t, "user2", "-member", sharedData{"username": "user1", "folderId": id, "role": ""})
	sharedDeny(t, "user1", "-member", sharedData{"username": "owner", "folderId": id, "role": ""})
	sharedDeny(t, "user1", "-member", sharedData{"username": "user2", "folderId": "second", "role": ""})
	sharedDeny(t, "user1", "-member", sharedData{"username": "user2", "folderId": id})
	sharedDo(t, "user1", "-member", sharedData{"username": "user2", "folderId": id, "role": "write"})
	if sharedDo(t, "user2", "-accept", invite)["already"] != true || readACL(t, "user2")[id] != "write" {
		t.Fatal("downgrade or duplicate")
	}
	info := sharedDo(t, "user1", "", nil)
	items := info["items"].([]sharedRoot)
	if len(items) != 1 || len(items[0].Members) != 3 || len(items[0].Invites) != 1 || items[0].Invites[0]["used"] != 2 || info["remainingGiB"] != int64(4) {
		t.Fatal(info)
	}
	sharedDo(t, "user1", "-member", sharedData{"username": "user2", "folderId": id, "role": ""})
	sharedDeny(t, "user2", "-accept", invite)
	if got := readACL(t, "user2"); !maps.Equal(got, memberGrants{"common": "write", "second": "write"}) {
		t.Fatal(got)
	}
	sharedDo(t, "user2", "-accept", newSharedInvite(t, "user1", id, "write"))
	sharedDo(t, "owner", "-permit", sharedData{"username": "user1", "gib": 0})
	sharedDeny(t, "user1", "-create", sharedData{"name": "Ещё", "gib": 1})
	revoke := newSharedInvite(t, "user1", id, "write")
	sharedDo(t, "owner", "-member", sharedData{"username": "user1", "folderId": id, "role": "read"})
	if _, e := membership("inspect", revoke); e == nil {
		t.Fatal("delegated invite survived revocation")
	}
	sharedDo(t, "owner", "-member", sharedData{"username": "user1", "folderId": id, "role": "write"})
	sharedDeny(t, "user1", "-invite", sharedData{"folderId": id, "role": "write", "days": 7, "limit": 1})
}

func TestSharedExistingMultiInviteAndWorkspace(t *testing.T) {
	wsFixture(t)
	wid := wsSetup(t)
	if e := wsMember(wid, "user2", true); e != nil {
		t.Fatal(e)
	}
	wsID := "ws_" + wid + "_ready"
	sharedDeny(t, "owner", "-invite", sharedData{"folderId": wsID, "role": "read", "days": 1, "limit": 1})
	sharedDeny(t, "user1", "-accept", wsInvite(t, wid))
	multi, e := membership("invite", sharedData{"grants": memberGrants{"common": "read", "first": "write"}, "days": 5, "limit": 1, "label": "Общее"})
	if e != nil {
		t.Fatal(e)
	}
	sharedDeny(t, "owner", "-revoke", sharedData{"folderId": "first", "id": multi["id"]})
	if sharedDo(t, "user2", "-accept", multi)["already"] != false || sharedDo(t, "user2", "-accept", multi)["already"] != true {
		t.Fatal("not idempotent")
	}
	want := memberGrants{"common": "write", "first": "write", "second": "write", wsID: "read", workspacePersonal(wid, "user2"): "write"}
	if got := readACL(t, "user2"); !maps.Equal(got, want) {
		t.Fatal(got)
	}
	single := newSharedInvite(t, "owner", "first", "write")
	sharedDo(t, "owner", "-member", sharedData{"folderId": "first", "username": "user2", "role": "read"})
	sharedDeny(t, "user2", "-accept", single)
	sharedDeny(t, "owner", "-revoke", sharedData{"folderId": "second", "id": single["id"]})
	sharedDo(t, "owner", "-revoke", sharedData{"folderId": "first", "id": single["id"]})
	if _, e = membership("inspect", single); e == nil {
		t.Fatal("revoked")
	}
}

func TestSharedInterruptedCreatorAndBudget(t *testing.T) {
	m := wsFixture(t)
	sharedDo(t, "owner", "-permit", sharedData{"username": "user1", "gib": 3})
	m.fail = "put"
	sharedDeny(t, "user1", "-create", sharedData{"name": "Первая", "gib": 1})
	m.fail = ""
	if len(sharedDo(t, "user1", "", nil)["items"].([]sharedRoot)) != 1 {
		t.Fatal("pending root not recovered")
	}
	var wg sync.WaitGroup
	var success atomic.Int32
	for i := range 10 {
		wg.Go(func() {
			_, e := sharedAction("user1", "shared-create", sharedData{"name": fmt.Sprintf("Папка %d", i), "gib": 1})
			if e == nil {
				success.Add(1)
			} else if e != sharedQuota {
				t.Error(e)
			}
		})
	}
	wg.Wait()
	if success.Load() != 2 || len(m.folders) != 6 {
		t.Fatal(success.Load(), len(m.folders))
	}
}

func TestSharedDisabledAndReusedIdentity(t *testing.T) {
	m := wsFixture(t)
	sharedDo(t, "owner", "-permit", sharedData{"username": "user1", "gib": 8})
	folder := sharedDo(t, "user1", "-create", sharedData{"name": "Обмен", "gib": 1})
	id := folder["id"].(string)
	m.users["user1"]["id"] = 77
	sharedDeny(t, "user1", "-invite", sharedData{"folderId": id, "role": "read", "days": 2, "limit": 3})
	sharedDeny(t, "user1", "-create", sharedData{"name": "Подмена", "gib": 1})
}
