package main

import (
	"encoding/base64"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"path/filepath"
	"strconv"
	"strings"
	"testing"
	"time"
)

const quickPath = "/Общая/обзор 1.mov"

type quickFixture struct {
	http.Handler
	t          *testing.T
	files      *historyDAVFS
	createOnly bool
}

func setupQuick(t *testing.T) quickFixture {
	t.Helper()
	historyFixture(t)
	// Repeated test runs share the same httptest address and process.
	authMu.Lock()
	oldAttempts := attempts
	attempts = map[string]counter{}
	authMu.Unlock()
	t.Cleanup(func() {
		authMu.Lock()
		attempts = oldAttempts
		authMu.Unlock()
	})
	t.Setenv("SPACE_SPOOL", t.TempDir())
	previous, original, current, host := davOrigin, policies, quick, domain
	domain = "fixture.test"
	files := &historyDAVFS{files: map[string]string{"/": collection, "/Общая": collection, quickPath: "old"}}
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		u, p, ok := r.BasicAuth()
		if !ok || u == "" || p != "test" {
			w.WriteHeader(401)
			return
		}
		if r.Method == "HEAD" || r.Method == "GET" {
			files.mu.Lock()
			defer files.mu.Unlock()
			data, exists := files.files[r.URL.Path]
			if !exists {
				w.WriteHeader(404)
				return
			}
			w.Header().Set("ETag", fmt.Sprintf("\"%x\"", data))
			w.Header().Set("Content-Length", strconv.Itoa(len(data)))
			if r.Method == "GET" {
				io.WriteString(w, data)
			}
			return
		}
		r.URL.Path = strings.TrimSuffix(r.URL.Path, "/")
		if r.URL.Path == "" {
			r.URL.Path = "/"
		}
		files.serve(w, r)
	}))
	davOrigin = srv.URL
	policies = map[string]accountInfo{}
	for _, user := range []string{"writer", "reader", "outsider", "owner"} {
		role := "write"
		if user == "reader" {
			role = "read"
		}
		account := accountInfo{Owner: user == "owner", expiry: time.Now().Add(time.Hour)}
		if user != "outsider" {
			account.Folders = []folderInfo{{Name: "Общая", Role: role, QuotaBytes: 1 << 30}}
		}
		policies[user] = account
	}
	handler := handler()
	quick.path = filepath.Join(t.TempDir(), "quick.sqlite3")
	t.Cleanup(func() {
		srv.Close()
		if quick.db != nil {
			quick.db.Close()
		}
		davOrigin, policies, quick, domain = previous, original, current, host
	})
	return quickFixture{handler, t, files, false}
}

func (f quickFixture) request(user, op string, body map[string]any, status int) string {
	f.t.Helper()
	b, _ := json.Marshal(body)
	method := "POST"
	if strings.HasPrefix(op, "download?") || op == "links" {
		method = "GET"
	}
	r := httptest.NewRequest(method, "https://"+domain+"/_space/api/quick-"+op, strings.NewReader(string(b)))
	r.Header.Set("X-Space", "1")
	r.Header.Set("Content-Type", "application/json")
	if user != "" {
		r.SetBasicAuth(user, "test")
	}
	w := httptest.NewRecorder()
	f.ServeHTTP(w, r)
	if w.Code != status {
		f.t.Fatalf("quick-%s got %d: %s, expected %d", op, w.Code, w.Body.String(), status)
	}
	return w.Body.String()
}

func (f quickFixture) link(user, session string, pending bool) string {
	f.t.Helper()
	result := f.request(user, "link", map[string]any{"path": quickPath, "session": session}, 200)
	var item struct {
		ID, URL string
		Pending bool
	}
	if json.Unmarshal([]byte(result), &item) != nil || item.Pending != pending || !quickID.MatchString(item.ID) || item.URL != "/space/quick.html#"+item.ID {
		f.t.Fatalf("invalid link %s", result)
	}
	return item.ID
}
func (f quickFixture) upload(session, op, body string, wants ...int) int {
	f.t.Helper()
	r := httptest.NewRequest("POST", "https://"+domain+"/_space/upload/v2/"+op, strings.NewReader(body))
	r.SetBasicAuth("writer", "test")
	r.Header.Set("X-Space-Session", session)
	r.Header.Set("X-Space-Size", "3")
	if !f.createOnly {
		r.Header.Set("X-Space-Overwrite", "1")
	}
	r.Header.Set("X-Space-Path", base64.RawURLEncoding.EncodeToString([]byte(quickPath)))
	r.Header.Set("X-Space-Offset", "0")
	w := httptest.NewRecorder()
	f.ServeHTTP(w, r)
	for _, n := range wants {
		if w.Code == n {
			return n
		}
	}
	f.t.Fatalf("v2/%s got %d: %s, expected %v", op, w.Code, w.Body.String(), wants)
	return 0
}

func TestQuickProgressPublishesOneVersion(t *testing.T) {
	f := setupQuick(t)
	id := strings.Repeat("a", 48)
	old := f.link("reader", "", false)
	waiting := f.link("writer", id, true)
	body := map[string]any{"id": waiting}
	f.request("", "status", body, 401)
	f.request("outsider", "status", body, 403)
	f.request("reader", "download?id="+waiting, nil, 409)
	f.upload(id, "start", "", 200)
	f.upload(id, "chunk", "new", 200)
	status := f.request("reader", "status", body, 200)
	if !strings.Contains(status, "\"offset\":3") || !strings.Contains(status, "\"ready\":false") {
		t.Fatal(status)
	}
	if s := f.request("reader", "download?id="+old, nil, 200); s != "old" {
		t.Fatal(s)
	}
	f.request("reader", "download?id="+waiting, nil, 409)
	f.request("owner", "link", map[string]any{"path": quickPath, "session": id}, 403)
	until := time.Now().Add(10 * time.Second)
	for f.upload(id, "finish", "", 202, 204) != 204 {
		if time.Now().After(until) {
			t.Fatal("publish timeout")
		}
		time.Sleep(20 * time.Millisecond)
	}
	if s := f.request("reader", "status", body, 200); !strings.Contains(s, "\"ready\":true") {
		t.Fatal(s)
	}
	f.request("reader", "download?id="+old, nil, 410)
	done := f.link("writer", id, false)
	for _, link := range []string{waiting, done} {
		if s := f.request("reader", "download?id="+link, nil, 200); s != "new" {
			t.Fatal(s)
		}
	}
	f.files.mu.Lock()
	f.files.files[quickPath] = "xyz" // same size, different ETag, even outside the portal
	f.files.mu.Unlock()
	f.request("reader", "download?id="+waiting, nil, 410)
	f.request("writer", "link", map[string]any{"path": quickPath, "session": id}, 410)
}
func TestQuickCreateOnlyAndBrowserSession(t *testing.T) {
	f := setupQuick(t)
	f.createOnly = true
	delete(f.files.files, quickPath)
	id := strings.Repeat("3", 48)
	f.upload(id, "start", "", 200)
	f.upload(id, "chunk", "mov", 200)
	release, e := lockPaths(t.Context(), false, quickPath)
	if e != nil {
		t.Fatal(e)
	}
	var link string
	func() {
		defer release()
		link = f.link("writer", id, true)
	}()
	f.request("reader", "download?id="+link, nil, 409)
	until := time.Now().Add(10 * time.Second)
	for f.upload(id, "finish", "", 202, 204) != 204 {
		if time.Now().After(until) {
			t.Fatal("publish timeout")
		}
		time.Sleep(20 * time.Millisecond)
	}
	sessionKey := token()
	authMu.Lock()
	sessions[sessionKey] = credentials{u: "reader", p: "test", until: time.Now().Add(time.Hour)}
	authMu.Unlock()
	defer func() { authMu.Lock(); delete(sessions, sessionKey); authMu.Unlock() }()
	r := httptest.NewRequest("GET", "https://"+domain+"/_space/api/quick-download?id="+link, nil)
	r.AddCookie(&http.Cookie{Name: cookieName, Value: sessionKey})
	w := httptest.NewRecorder()
	f.ServeHTTP(w, r)
	if w.Code != 200 || w.Body.String() != "mov" || !strings.HasPrefix(w.Header().Get("Content-Disposition"), "attachment;") {
		t.Fatal(w.Code, w.Body.String())
	}
}
func TestQuickRefusesRevokedExpiredAndCancelled(t *testing.T) {
	f := setupQuick(t)
	f.request("reader", "link", map[string]any{"path": quickPath, "session": strings.Repeat("a", 48)}, 403)
	f.request("outsider", "link", map[string]any{"path": quickPath}, 403)
	for _, d := range []map[string]any{{"path": "/Общая/../private"}, {"path": quickPath, "days": 31}, {"path": quickPath, "public": true}, {"path": quickPath, "session": "!"}} {
		f.request("owner", "link", d, 400)
	}
	for i, session := range []string{strings.Repeat("b", 48), strings.Repeat("c", 48)} {
		id := f.link("writer", session, true)
		want := 404
		if i == 1 {
			f.upload(session, "start", "", 200)
			want = 204
		}
		f.upload(session, "cancel", "", want)
		f.request("writer", "status", map[string]any{"id": id}, 410)
	}
	link := f.link("reader", "", false)
	if s := f.request("writer", "links", nil, 200); strings.Contains(s, link) {
		t.Fatal("foreign links visible")
	}
	if s := f.request("owner", "links", nil, 200); !strings.Contains(s, link) {
		t.Fatal("owner cannot see link")
	}
	f.request("writer", "revoke", map[string]any{"id": link}, 410)
	f.request("owner", "revoke", map[string]any{"id": link}, 200)
	f.request("reader", "download?id="+link, nil, 410)
	link = f.link("writer", "", false)
	if _, e := quick.db.Exec("UPDATE links SET expires=0 WHERE id=?", link); e != nil {
		t.Fatal(e)
	}
	f.request("reader", "download?id="+link, nil, 410)
	link = f.link("writer", "", false)
	policies["writer"] = policies["outsider"]
	f.request("reader", "download?id="+link, nil, 403)
	policies["writer"] = policies["owner"]
	if e := quickChanged("writer", "/Общая", "", ""); e != nil {
		t.Fatal(e)
	}
	f.request("reader", "download?id="+link, nil, 410)
}
