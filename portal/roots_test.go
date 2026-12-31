package main

import (
	"context"
	"database/sql"
	"encoding/json"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"
)

// Existing fixtures expect additive owner mounts to keep connections.
// Destructive policy edits explicitly invalidate existing DAV sessions.
type rootAdminFixture struct {
	*memberMock
	t       *testing.T
	cleaner string
}

func (m *rootAdminFixture) RoundTrip(r *http.Request) (*http.Response, error) {
	p := strings.TrimPrefix(r.URL.Path, "/api/v2")
	if r.Method == "PUT" && p == "/users/owner" && r.URL.Query().Get("disconnect") == "1" {
		r.URL.RawQuery = "disconnect=0"
	}
	if r.Method == "POST" && p == "/users" {
		var b struct {
			memberPolicy
			Username string `json:"username"`
			Exp      int64  `json:"expiration_date"`
		}
		if e := json.NewDecoder(r.Body).Decode(&b); e != nil {
			return nil, e
		}
		if len(b.Mounts) != 1 || b.Mounts[0].Name != "first" || b.Mounts[0].Path != "/Archive" || strings.Join(b.Permissions["/Archive"], ",") != "list,delete" ||
			!strings.HasPrefix(b.Username, "sdclean_") || b.Exp <= time.Now().UnixMilli() {
			m.t.Error("unexpected cleanup scope")
		}
		m.cleaner = b.Username
		return &http.Response{StatusCode: 201, Body: io.NopCloser(strings.NewReader(""))}, nil
	}
	if r.Method == "DELETE" && p == "/users/"+m.cleaner {
		m.cleaner = ""
		return &http.Response{StatusCode: 200, Body: io.NopCloser(strings.NewReader(""))}, nil
	}
	return m.memberMock.RoundTrip(r)
}
func rootFixture(t *testing.T) *rootAdminFixture {
	t.Helper()
	m := &rootAdminFixture{memberMock: wsFixture(t), t: t}
	memberClient = &http.Client{Transport: m}
	return m
}
func TestRootLifecycleAndRecovery(t *testing.T) {
	m := rootFixture(t)
	j := historyFixture(t)
	j.space = spaceIdentity
	v := historyRow{Path: "/Участник 1/file", User: "user1", Action: "replace", space: "first", archive: strings.Repeat("a", 64) + ".tar"}
	if e := j.stage(&v); e != nil {
		t.Fatal(e)
	}
	j.finish(&v, true, false)
	d := sharedData{"folderId": "first", "name": "Работа", "gib": 32}
	for _, op := range []string{"-inspect", "-edit", "-archive", "-restore", "-purge", "-template", "-template-delete", "-preview"} {
		sharedDeny(t, "user1", op, d)
	}
	sharedDeny(t, "owner", "-edit", sharedData{"folderId": "first", "name": "Общая", "gib": 15})
	sharedDeny(t, "owner", "-edit", sharedData{"folderId": "first", "name": "Работа", "gib": 15, "expectedName": "Участник 2"})
	sharedDeny(t, "owner", "-edit", sharedData{"folderId": "first", "name": "Работа", "gib": 15, "expectedGiB": 9})
	m.folders["first"]["used_quota_size"] = int64(10 << 30)
	sharedDeny(t, "owner", "-edit", sharedData{"folderId": "first", "name": "Работа", "gib": 9})
	release, e := lockPaths(context.Background(), false, "/Участник 1/file")
	if e != nil {
		t.Fatal(e)
	}
	if stats := sharedDo(t, "owner", "-inspect", d); stats["activeWrites"] != 1 || stats["usedBytes"] != int64(10<<30) {
		t.Fatal(stats)
	}
	sharedDeny(t, "owner", "-edit", d)
	release()
	m.fail = "put"
	sharedDeny(t, "owner", "-edit", d)
	m.fail = ""
	info := sharedDo(t, "owner", "", nil)
	if v := info["items"].([]sharedRoot)[1]; v.Name != "Работа" || v.QuotaGiB != 32 || v.UsedBytes != 10<<30 {
		t.Fatal(v)
	}
	if _, e = profile("user1"); e != nil {
		t.Fatal(e)
	}
	if versions, e := j.versions("user1", "/Работа/file"); e != nil || len(versions) != 1 {
		t.Fatal(versions, e)
	}
	sharedDeny(t, "owner", "-create", sharedData{"name": "Участник 1", "gib": 1})
	if _, e = membership("workspace-create", sharedData{"name": "Участник 1", "readyGiB": 1, "inboxGiB": 3, "personalGiB": 2}); e != rootReserved {
		t.Fatal("workspace reused old path", e)
	}
	invite := newSharedInvite(t, "owner", "first", "write")
	if _, e = groupAction("owner", "group-save", sharedData{"name": "Группа", "members": []string{"user2"}, "grants": memberGrants{"first": "read"}}); e != nil {
		t.Fatal(e)
	}
	preview := sharedDo(t, "owner", "-preview", sharedData{"username": "user2"})["items"].([]map[string]any)
	if len(preview) != 3 || preview[1]["role"] != "read" || preview[1]["direct"] != "" || preview[1]["groups"].([]string)[0] != "Группа" {
		t.Fatal(preview)
	}
	sharedDeny(t, "user2", "-leave", d)
	sharedDeny(t, "owner", "-archive", sharedData{"folderId": "first", "name": "Участник 1"})
	m.fail = "put"
	sharedDeny(t, "owner", "-archive", d)
	m.fail = ""
	archived := sharedDo(t, "owner", "", nil)["archive"].([]archivedRoot)
	if len(archived) != 1 || archived[0].Name != "Работа" || archived[0].Expires-archived[0].Archived != 30*86400 {
		t.Fatal(archived)
	}
	for _, u := range []string{"owner", "user1", "user2"} {
		if readACL(t, u)["first"] != "" {
			t.Fatal("stale policy", u)
		}
		if _, e = profile(u); e != nil {
			t.Fatal(e)
		}
	}
	if _, e = people(); e != nil {
		t.Fatal(e)
	}
	sharedDeny(t, "owner", "-restore", d)
	d["name"] = "Личное"
	sharedDo(t, "owner", "-restore", d)
	if versions, e := j.versions("owner", "/Личное/file"); e != nil || len(versions) != 0 {
		t.Fatal(versions, e)
	}
	sharedDeny(t, "user2", "-accept", invite)
	if readACL(t, "owner")["first"] != "write" || readACL(t, "user2")["first"] != "" || readACL(t, "user1")["first"] != "" {
		t.Fatal("restore leaked")
	}
	sharedDo(t, "owner", "-member", sharedData{"folderId": "first", "username": "user1", "role": "read"})
	sharedDo(t, "user1", "-leave", d)
	if readACL(t, "user1")["first"] != "" {
		t.Fatal("leave failed")
	}
	sharedDeny(t, "owner", "-purge", d)
}
func TestRootLastFolderAndWorkspaceNames(t *testing.T) {
	rootFixture(t)
	sharedDo(t, "owner", "-member", sharedData{"username": "user1", "folderId": "common", "role": ""})
	d := sharedData{"folderId": "first", "name": "Участник 1"}
	v := sharedDo(t, "owner", "-inspect", d)
	if names := v["lastFolder"].([]string); len(names) != 1 || names[0] != "user1" {
		t.Fatal(v)
	}
	sharedDeny(t, "user1", "-leave", d)
	sharedDo(t, "owner", "-archive", d)
	if _, e := profile("user1"); e == nil {
		t.Fatal("access survived archive")
	}
	id := wsSetup(t)
	if _, e := memberWithStore(func(s *memberStore) (map[string]any, error) {
		_, e := s.db.Exec("INSERT INTO reserved_paths(name) VALUES(?)", "съёмка · user2")
		return nil, e
	}); e != nil {
		t.Fatal(e)
	}
	if e := wsMember(id, "user2", true); e != rootReserved {
		t.Fatal("workspace personal folder reused reserved name", e)
	}
	sharedDo(t, "owner", "", nil)
}
func rootDAV(t *testing.T, files map[string]string) *historyDAVFS {
	t.Helper()
	fs := &historyDAVFS{files: files}
	srv := httptest.NewServer(http.HandlerFunc(fs.serve))
	old := davOrigin
	davOrigin = srv.URL
	t.Cleanup(func() { srv.Close(); davOrigin = old })
	return fs
}
func TestRootTemplateOnlyCopiesDirectories(t *testing.T) {
	rootFixture(t)
	fs := rootDAV(t, map[string]string{"/Общая": collection, "/Общая/📁": collection, "/Общая/📁/second": collection, "/Общая/📁/file": "secret", "/New": collection})
	r := httptest.NewRequest("POST", "/", nil)
	c := credentials{u: "owner", p: "fixture"}
	template, e := sharedRequest(r, c, "shared-template", sharedData{"folderId": "common", "name": "Структура"})
	if e != nil || template["count"] != 2 {
		t.Fatal(e, template)
	}
	d := sharedData{"name": "New", "gib": 2, "templateId": template["id"]}
	sharedDeny(t, "user2", "-create", d)
	if _, e = sharedRequest(r, c, "shared-create", d); e != nil {
		t.Fatal(e)
	}
	sharedDo(t, "owner", "-template-delete", template)
	fs.mu.Lock()
	defer fs.mu.Unlock()
	if fs.files["/New/📁/second"] != collection || fs.files["/New/📁/file"] != "" || fs.files["/Общая/📁/file"] != "secret" {
		t.Fatal(fs.files)
	}
}
func TestRootArchiveOnlyRevokesLinksForThisMount(t *testing.T) {
	rootFixture(t)
	oldQuick, oldDrop := quick, guestDrops
	quick = &quickStore{path: "secrets/test-quick.sqlite3"}
	guestDrops = &dropStore{dir: t.TempDir()}
	t.Cleanup(func() {
		if quick.db != nil {
			quick.db.Close()
		}
		if guestDrops.db != nil {
			guestDrops.db.Close()
		}
		quick, guestDrops = oldQuick, oldDrop
	})
	db, e := guestDrops.open(true)
	if e != nil {
		t.Fatal(e)
	}
	expiry := time.Now().Add(time.Hour).UnixMilli()
	if _, e = db.Exec("INSERT INTO links VALUES('a','/Участник 1','first',?,100),('b','/Участник 2','second',?,100)", expiry, expiry); e != nil {
		t.Fatal(e)
	}
	for id, p := range map[string]string{"a": "/Участник 1/test", "b": "/Участник 10/test"} {
		if e = quick.save(quickLink{id: id, user: "owner", p: p, expires: expiry}); e != nil {
			t.Fatal(e)
		}
	}
	revoked := make(chan string, 2)
	backend := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/user/token":
			io.WriteString(w, `{"access_token":"fake"}`)
		case "/user/logout":
			w.WriteHeader(200)
		case "/user/shares":
			io.WriteString(w, `[{"id":"one","description":"Space:file","scope":1,"paths":["/Участник 1/test"]},{"id":"two","description":"Space:file","scope":1,"paths":["/Участник 10/test"]}]`)
		default:
			if r.Method != "DELETE" {
				t.Error("wrong share operation")
			}
			revoked <- r.URL.Path
			w.WriteHeader(204)
		}
	}))
	defer backend.Close()
	orig := apiOrigin
	apiOrigin = backend.URL
	defer func() { apiOrigin = orig }()
	r := httptest.NewRequest("POST", "/", nil)
	c := credentials{u: "owner", p: "fixture"}
	d := sharedData{"folderId": "first", "name": "Участник 1"}
	v, e := sharedRequest(r, c, "shared-inspect", d)
	if e != nil || v["links"] != 3 || len(revoked) != 0 {
		t.Fatal(v, e)
	}
	if _, e = sharedRequest(r, c, "shared-archive", d); e != nil {
		t.Fatal(e)
	}
	if len(revoked) != 1 || <-revoked != "/user/shares/one" {
		t.Fatal("wrong public link revoked")
	}
	for _, db := range []*sql.DB{db, quick.db} {
		var id string
		if e = db.QueryRow("SELECT group_concat(id) FROM links WHERE expires>0").Scan(&id); e != nil || id != "b" {
			t.Fatal(id, e)
		}
	}
}

func TestRootPurgeDetachedOnly(t *testing.T) {
	m := rootFixture(t)
	d := sharedData{"name": "Участник 1", "folderId": "first"}
	sharedDo(t, "owner", "-archive", d)
	if e := cleanupRoots(); e != nil {
		t.Fatal(e)
	}
	sharedDeny(t, "owner", "-purge", sharedData{"name": "Участник 2", "folderId": "first"})
	sharedDo(t, "owner", "-purge", d)
	sharedDeny(t, "owner", "-restore", sharedData{"name": "New", "folderId": "first"})
	fs := rootDAV(t, map[string]string{"/Archive": collection, "/Archive/dir": collection, "/Archive/dir/file": "one", "/keep": "safe"})
	m.folders["first"]["users"] = []string{"other"}
	if e := cleanupRoots(); e != memberMismatch {
		t.Fatal(e)
	}
	delete(m.folders["first"], "users")
	if e := cleanupRoots(); e != nil {
		t.Fatal(e)
	}
	if m.cleaner != "" || len(sharedDo(t, "owner", "", nil)["archive"].([]archivedRoot)) != 0 {
		t.Fatal("cleanup not committed")
	}
	fs.mu.Lock()
	defer fs.mu.Unlock()
	if fs.files["/keep"] != "safe" || len(fs.files) != 2 {
		t.Fatal(fs.files)
	}
}
