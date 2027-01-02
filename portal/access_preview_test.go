package main

import (
	"maps"
	"slices"
	"testing"
)

func previewRoles(t *testing.T, data map[string]any, key string) memberGrants {
	t.Helper()
	g := memberGrants{}
	for _, f := range data[key].([]map[string]any) {
		id := field(f, "id")
		if id == "" || g[id] != "" {
			t.Fatal("missing or duplicate folder", f)
		}
		g[id] = field(f, "role")
	}
	return g
}

func TestAccessPreviewInvite(t *testing.T) {
	m := memberFixtureStart(t)
	const op = "-preview-change"
	grants := memberGrants{"first": "read", "common": "write"}
	input := sharedData{"grants": grants}
	sharedDeny(t, "user1", op, input)
	sharedDeny(t, "owner", op, sharedData{"grants": memberGrants{}})
	sharedDeny(t, "owner", op, sharedData{"grants": memberGrants{"unknown": "write"}})
	sharedDeny(t, "owner", op, sharedData{"grants": memberGrants{"first": "admin"}})
	sharedDeny(t, "owner", op, sharedData{"username": "owner", "grants": grants})
	sharedDeny(t, "owner", op, sharedData{"username": "absent", "grants": grants})
	view := sharedDo(t, "owner", op, input)
	if !maps.Equal(previewRoles(t, view, "folders"), grants) || view["before"] != nil {
		t.Fatal(view)
	}
	users, err := people()
	if err != nil || len(users["invites"].([]map[string]any)) != 0 || m.posts != 0 {
		t.Fatal("preview has side effects", err)
	}
	invite := memberTestInvite(t, 1)
	member, err := memberTestJoin(invite["token"], "guest")
	if err != nil || !maps.Equal(previewRoles(t, member, "folders"), grants) {
		t.Fatal(member, err)
	}
}

func TestAccessPreviewInheritedChanges(t *testing.T) {
	m := memberFixtureStart(t)
	g, err := groupAction("owner", "group-save", sharedData{"name": "Team", "members": []string{"user1"}, "grants": memberGrants{"second": "write", "common": "read"}})
	if err != nil {
		t.Fatal(err)
	}
	input := sharedData{"username": "user1", "grants": memberGrants{"second": "read"}}
	sharedDeny(t, "user1", "-preview-change", input)
	sharedDeny(t, "owner", "-preview-change", input)
	input["groupRev"] = g["rev"]
	m.fail = "put"
	view := sharedDo(t, "owner", "-preview-change", input)
	before := memberGrants{"common": "write", "first": "write", "second": "write"}
	after := memberGrants{"common": "read", "second": "write"}
	if !maps.Equal(readACL(t, "user1"), before) || !maps.Equal(previewRoles(t, view, "before"), before) || !maps.Equal(previewRoles(t, view, "folders"), after) {
		t.Fatal(view)
	}
	for _, f := range view["folders"].([]map[string]any) {
		if !slices.Equal(f["groups"].([]string), []string{"Team"}) || f["inherited"] != f["role"] {
			t.Fatal(f)
		}
	}
	m.fail = ""
	if _, err = membership("member", input); err != nil {
		t.Fatal(err)
	}
	actual, err := profile("user1")
	if err != nil || !maps.Equal(previewRoles(t, actual, "folders"), after) {
		t.Fatal(actual, err)
	}
	if _, err = groupAction("owner", "group-delete", g); err != nil {
		t.Fatal(err)
	}
	sharedDeny(t, "owner", "-preview-change", input)
	if _, err = membership("member", input); err != groupConflict {
		t.Fatal("stale revision accepted", err)
	}
}

func TestAccessPreviewWorkspaces(t *testing.T) {
	wsFixture(t)
	id := wsSetup(t)
	inv := wsInvite(t, id)
	if _, err := membership("workspace-accept", sharedData{"username": "user1", "token": inv["token"]}); err != nil {
		t.Fatal(err)
	}
	input := sharedData{"username": "user1", "grants": memberGrants{"common": "read"}}
	view := sharedDo(t, "owner", "-preview-change", input)
	after := previewRoles(t, view, "folders")
	if len(after) != 3 || after["common"] != "read" {
		t.Fatal(after)
	}
	for k, role := range readACL(t, "user1") {
		if wid, _ := workspaceField(k); wid != "" {
			if after[k] != role {
				t.Fatal("workspace disappeared", after)
			}
			injected := memberGrants{k: "write"}
			sharedDeny(t, "owner", "-preview-change", sharedData{"grants": injected})
			sharedDeny(t, "owner", "-preview-change", sharedData{"username": "user1", "grants": injected})
		}
	}
	if _, err := membership("member", input); err != nil {
		t.Fatal(err)
	}
	if !maps.Equal(after, readACL(t, "user1")) {
		t.Fatal("saved permissions differ from preview")
	}
}
