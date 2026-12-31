package main

import (
	"bytes"
	"crypto/sha256"
	"database/sql"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"slices"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

// All calls, including the admin login, go through an in-memory RoundTripper.
// No live credentials, listener or remote server is needed.
const memberFixture = `{
  "owner": "owner",
  "spaces": [
    {"id":"common","name":"Общая","gib":80,"members":["user1","user2"]},
    {"id":"first","name":"Участник 1","gib":30,"members":["user1"]},
    {"id":"second","name":"Участник 2","gib":30,"members":["user2"]}
  ]
}`
const memberTestPassword = "test-only-secret-2448"

type memberMock struct {
	mu                      sync.Mutex
	users                   map[string]map[string]any
	fail                    string
	posts                   int
	folders                 map[string]map[string]any
	folderGets, folderLists int
}

func memberFixtureStart(t *testing.T) *memberMock {
	t.Helper()
	t.Chdir(t.TempDir())
	t.Setenv("SPACE_MANAGED_MARK", "Test ownership")
	t.Setenv("SPACE_ADMIN_USER", "admin-user")
	t.Setenv("SPACE_API", "http://test.invalid/api/v2")
	if err := os.Mkdir("secrets", 0700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile("secrets/admin", []byte("test-admin-password\n"), 0600); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile("access.json", []byte("\ufeff"+memberFixture), 0600); err != nil {
		t.Fatal(err)
	}
	c, err := memberReadConfig()
	if err != nil {
		t.Fatal(err)
	}
	m := &memberMock{users: map[string]map[string]any{}}
	for name, grants := range c.users {
		body, err := memberBody(name, memberExpected(c, name, grants, nil), nil)
		if err != nil {
			t.Fatal(err)
		}
		body["id"] = len(m.users) + 1
		body["additional_info"] = "keep this value"
		body["password"] = "redacted"
		m.users[name] = body
	}
	previous := memberClient
	memberClient = &http.Client{Transport: m}
	t.Cleanup(func() { memberClient = previous })
	return m
}

func (m *memberMock) RoundTrip(req *http.Request) (*http.Response, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	send := func(code int, v any) (*http.Response, error) {
		raw, err := json.Marshal(v)
		if err != nil {
			return nil, err
		}
		return &http.Response{StatusCode: code, Header: make(http.Header), Body: io.NopCloser(bytes.NewReader(raw))}, nil
	}
	if req.URL.Host != "test.invalid" {
		return send(403, nil)
	}
	path := strings.TrimPrefix(req.URL.Path, "/api/v2")
	if path == "/token" {
		u, p, ok := req.BasicAuth()
		if !ok || u != "admin-user" || p != "test-admin-password" {
			return send(401, nil)
		}
		return send(200, map[string]any{"access_token": "fake"})
	}
	if req.Header.Get("Authorization") != "Bearer fake" {
		return send(401, nil)
	}
	if path == "/logout" {
		return send(200, nil)
	}
	var body map[string]any
	if req.Body != nil {
		defer req.Body.Close()
		if err := json.NewDecoder(req.Body).Decode(&body); err != nil {
			return nil, err
		}
	}
	if m.folders != nil && path == "/folders" {
		if req.Method == "POST" {
			if m.fail == "before-folder" {
				return send(500, nil)
			}
			id := body["name"].(string)
			if _, exists := m.folders[id]; exists {
				return send(409, nil)
			}
			m.folders[id] = body
			if m.fail == "after-folder" {
				return nil, errors.New("lost folder response")
			}
			return send(201, body)
		}
		m.folderLists++
		list := []map[string]any{}
		for _, f := range m.folders {
			list = append(list, f)
		}
		return send(200, list)
	}
	if strings.HasPrefix(path, "/folders/") {
		key := strings.TrimPrefix(path, "/folders/")
		m.folderGets++
		if m.folders != nil {
			if f, ok := m.folders[key]; ok {
				return send(200, f)
			}
			return send(404, nil)
		}
		if m.fail == "folder" {
			return send(404, nil)
		}
		return send(200, map[string]any{"description": "Test ownership", "mapped_path": "/srv/sftpgo/data/spaces/" + key, "used_quota_size": 234})
	}
	if path == "/users" && req.Method == "GET" {
		offset, _ := strconv.Atoi(req.URL.Query().Get("offset"))
		names := []string{}
		for k := range m.users {
			names = append(names, k)
		}
		slices.Sort(names)
		result := []map[string]any{}
		for _, n := range names[offset:min(offset+100, len(names))] {
			result = append(result, m.users[n])
		}
		return send(200, result)
	}
	if path == "/users" && req.Method == "POST" {
		m.posts++
		if m.fail == "before" {
			return send(400, map[string]any{"error": "private API response"})
		}
		name := body["username"].(string)
		if m.users[name] != nil || body["status"] != float64(0) || body["password"] != memberTestPassword {
			return send(409, nil)
		}
		delete(body, "password")
		body["id"] = len(m.users) + 1
		m.users[name] = body
		if m.fail == "after" {
			return nil, errors.New("private transport response")
		}
		return send(201, body)
	}
	name := strings.TrimPrefix(path, "/users/")
	user := m.users[name]
	if user == nil {
		return send(404, nil)
	}
	if req.Method == "GET" {
		return send(200, user)
	}
	if req.Method == "PUT" {
		expected := "1"
		if name == "owner" {
			expected = "0"
		}
		if req.URL.Query().Get("disconnect") != expected || body["password"] != nil {
			return send(400, nil)
		}
		m.users[name] = body
		if m.fail == "put" {
			return nil, errors.New("lost update acknowledgement")
		}
		return send(200, nil)
	}
	return send(400, nil)
}

func memberTestInvite(t *testing.T, limit int) map[string]any {
	t.Helper()
	data, err := membership("invite", map[string]any{"label": "Группа", "limit": float64(limit), "days": float64(7), "grants": map[string]any{"common": "write", "first": "read"}})
	if err != nil {
		t.Fatal(err)
	}
	return data
}

func memberTestJoin(token any, name string) (map[string]any, error) {
	return membership("join", map[string]any{"token": token, "username": name, "password": memberTestPassword})
}

func TestMembersConcurrentLimit(t *testing.T) {
	m := memberFixtureStart(t)
	inv := memberTestInvite(t, 40)
	token := inv["token"].(string)
	before, err := membership("inspect", inv)
	if err != nil || before["remaining"] != 40 {
		t.Fatal(before, err)
	}
	var success atomic.Int32
	var wg sync.WaitGroup
	for i := range 54 {
		wg.Go(func() {
			_, err := memberTestJoin(token, fmt.Sprintf("person%d", i))
			if err == nil {
				success.Add(1)
			} else if err != memberBadInvite {
				t.Errorf("unexpected registration error: %v", err)
			}
		})
	}
	wg.Wait()
	if success.Load() != 40 || m.posts != 40 || len(m.users) != 43 {
		t.Fatal(success.Load(), m.posts, len(m.users))
	}
	cfg, err := memberReadConfig()
	if err != nil || len(cfg.users) != 43 {
		t.Fatal(err)
	}
	out, err := people()
	if err != nil {
		t.Fatal(err)
	}
	if out["invites"].([]map[string]any)[0]["used"] != 40 || len(out["members"].([]map[string]any)) != 43 {
		t.Fatal("wrong usage or membership")
	}
	if _, err = membership("inspect", inv); err != memberBadInvite {
		t.Fatal(err)
	}
	if err = filepath.WalkDir(".", func(path string, d os.DirEntry, e error) error {
		if e != nil || d.IsDir() {
			return e
		}
		b, e := os.ReadFile(path)
		if bytes.Contains(b, []byte(memberTestPassword)) || bytes.Contains(b, []byte(token)) {
			t.Errorf("credential in %s", path)
		}
		return e
	}); err != nil {
		t.Fatal(err)
	}
}

func TestMembersRolesAndRevoke(t *testing.T) {
	m := memberFixtureStart(t)
	owner, err := profile("owner")
	if err != nil || owner["owner"] != true || owner["capacityBytes"] != int64(140<<30) {
		t.Fatal(owner, err)
	}
	inv := memberTestInvite(t, 2)
	for _, login := range []string{"owner", "user1", "admin-user"} {
		if _, err = memberTestJoin(inv["token"], login); err != memberOccupied {
			t.Fatal(login, err)
		}
	}
	if _, err = membership("member", map[string]any{"username": "owner", "grants": map[string]any{}}); err != memberOwnerProtected {
		t.Fatal(err)
	}
	who, err := memberTestJoin(inv["token"], "friend")
	if err != nil || who["capacityBytes"] != int64(110<<30) {
		t.Fatal(who, err)
	}
	folders := who["folders"].([]map[string]any)
	if folders[1]["usedBytes"] != int64(234) || folders[1]["role"] != "read" {
		t.Fatal(folders)
	}
	set := func(name string, g map[string]any) {
		t.Helper()
		if _, err := membership("member", map[string]any{"username": name, "grants": g}); err != nil {
			t.Fatal(err)
		}
	}
	set("user1", map[string]any{"first": "read"})
	if m.users["user1"]["additional_info"] != "keep this value" {
		t.Fatal("dropped unrelated field")
	}
	set("friend", map[string]any{"second": "read"})
	who, err = profile("friend")
	if err != nil || who["capacityBytes"] != int64(30<<30) {
		t.Fatal(who, err)
	}
	set("friend", map[string]any{})
	if m.users["friend"]["status"] != float64(0) || len(m.users["friend"]["virtual_folders"].([]any)) != 0 {
		t.Fatal("revoke did not disable account")
	}
	if _, err = profile("friend"); err != memberDenied {
		t.Fatal(err)
	}
	delete(m.users, "friend")
	if _, err = memberTestJoin(inv["token"], "friend"); err != memberOccupied {
		t.Fatal(err)
	}
	if _, err = membership("revoke", inv); err != nil {
		t.Fatal(err)
	}
	if _, err = membership("inspect", inv); err != memberBadInvite {
		t.Fatal(err)
	}
	out, err := people()
	if err != nil || len(out["invites"].([]map[string]any)) != 0 {
		t.Fatal(out, err)
	}
}

func TestMembersRecover(t *testing.T) {
	m := memberFixtureStart(t)
	inv := memberTestInvite(t, 3)
	m.fail = "before"
	if _, err := memberTestJoin(inv["token"], "alice"); err == nil || strings.Contains(err.Error(), "private") {
		t.Fatal(err)
	}
	view, err := membership("inspect", inv)
	if err != nil || view["remaining"] != 3 {
		t.Fatal(view, err)
	}
	m.fail = "after"
	if _, err = memberTestJoin(inv["token"], "alice"); err != nil {
		t.Fatal(err)
	}
	m.fail = "put"
	if _, err = memberTestJoin(inv["token"], "bob"); err != memberUnavailable {
		t.Fatal(err)
	}
	m.fail = ""
	view, err = membership("inspect", inv)
	if err != nil || view["remaining"] != 1 || m.posts != 3 {
		t.Fatal(view, err, m.posts)
	}
	if _, err = profile("bob"); err != nil {
		t.Fatal(err)
	}
	m.fail = "put"
	if _, err = membership("member", map[string]any{"username": "alice", "grants": map[string]any{}}); err != memberUnavailable {
		t.Fatal(err)
	}
	m.fail = ""
	if _, err = people(); err != nil {
		t.Fatal(err)
	}
	if _, err = profile("alice"); err != memberDenied {
		t.Fatal(err)
	}
}

func TestMembersValidate(t *testing.T) {
	m := memberFixtureStart(t)
	for _, limit := range []any{float64(0), 1001, 1.1, true, nil, "4"} {
		if _, err := membership("invite", map[string]any{"label": "group", "limit": limit, "days": 7, "grants": map[string]any{"first": "write"}}); err == nil {
			t.Fatal(limit)
		}
	}
	for _, grants := range []any{nil, map[string]any{}, map[string]any{"first": "admin"}, map[string]any{"unknown": "read"}} {
		if _, err := membership("invite", map[string]any{"label": "x", "limit": 1, "days": 7, "grants": grants}); err != memberBadGrants {
			t.Fatal(err)
		}
	}
	inv := memberTestInvite(t, 2)
	for _, password := range []any{"short", "$2a$123456789123456", " test-me-please", true} {
		if _, err := membership("join", map[string]any{"token": inv["token"], "username": "friend", "password": password}); err == nil {
			t.Fatal("invalid password accepted")
		}
	}
	m.fail = "folder"
	if _, err := memberTestJoin(inv["token"], "friend"); err != memberMismatch || m.posts != 0 {
		t.Fatal(err)
	}
	m.fail = ""
	m.users["user1"]["permissions"] = map[string][]string{"/": {"*"}}
	if _, err := profile("user1"); err != memberMismatch {
		t.Fatal(err)
	}
}

// The Python portal stored SHA-256 as raw BLOBs, JSON grants as TEXT, times
// in milliseconds and NULL for an account whose id is not yet known.
func TestMembersLegacyIntent(t *testing.T) {
	m := memberFixtureStart(t)
	inv := memberTestInvite(t, 1)
	token := strings.Repeat("X", 43)
	digest := sha256.Sum256([]byte(token))
	db, err := sql.Open("sqlite", memberDBPath)
	if err != nil {
		t.Fatal(err)
	}
	defer db.Close()
	grants := `{"first": "read"}`
	if _, err = db.Exec("UPDATE invites SET digest=?, grants=?, used=1,uses=2 WHERE id=?", digest[:], grants, inv["id"]); err != nil {
		t.Fatal(err)
	}
	if _, err = db.Exec("INSERT INTO pending VALUES(1,?,?,?,?,NULL)", "staged", grants, inv["id"], "Space pending abc"); err != nil {
		t.Fatal(err)
	}
	m.users["staged"] = map[string]any{"id": 10, "username": "staged", "description": "Space pending abc", "status": 0, "home_dir": "/srv/sftpgo/data/homes/staged"}
	view, err := membership("inspect", map[string]any{"token": token})
	if err != nil || view["remaining"] != 1 || m.posts != 0 {
		t.Fatal(view, err)
	}
	if p, err := profile("staged"); err != nil || p["capacityBytes"] != int64(30<<30) {
		t.Fatal(p, err)
	}
	if _, err = db.Exec("UPDATE invites SET expires=?", time.Now().UnixMilli()-1); err != nil {
		t.Fatal(err)
	}
	if _, err = memberTestJoin(token, "another"); err != memberBadInvite {
		t.Fatal(err)
	}
}
