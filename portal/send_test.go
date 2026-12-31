package main

import (
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"strings"
	"testing"
	"time"
)

func newTestOutbox(t *testing.T) *sendStore {
	t.Helper()
	t.Chdir(t.TempDir())
	if e := os.WriteFile("access.json", []byte(`{"owner":"owner","spaces":[{"id":"common","name":"Общая","gib":1,"readers":["viewer"]}]}`), 0600); e != nil {
		t.Fatal(e)
	}
	t.Setenv("SPACE_SEND_USER_BYTES", "9")
	t.Setenv("SPACE_SEND_MAX_BYTES", "16")
	s := &sendStore{dir: t.TempDir()}
	if e := s.init(); e != nil {
		t.Fatal(e)
	}
	t.Cleanup(func() { s.db.Close() })
	return s
}
func TestSendResumeAndDownload(t *testing.T) {
	s := newTestOutbox(t)
	if !sendAllowed("owner") || sendAllowed("viewer") || sendAllowed("absent") {
		t.Fatal("sender roles")
	}
	v, e := s.create("owner", sendArgs{Name: "тест.zip", Size: 8, DeleteFirst: true, Password: "example"})
	if e != nil {
		t.Fatal(e)
	}
	if _, e = s.create("owner", sendArgs{Name: "more", Size: 2}); e != sendSpace {
		t.Fatal("unwritten bytes not reserved", e)
	}
	if _, e = s.manage("viewer", "revoke", v.ID); e != sendGone {
		t.Fatal("wrong owner", e)
	}
	if _, e = s.part("owner", v.ID, 0, 4, strings.NewReader("a")); e == nil {
		t.Fatal("short write")
	}
	if _, e = s.part("owner", v.ID, 0, 4, strings.NewReader("abcd")); e != nil {
		t.Fatal(e)
	}
	if _, e = s.manage("owner", "finish", v.ID); e != sendMismatch {
		t.Fatal("early publish", e)
	}
	if e = s.db.Close(); e != nil {
		t.Fatal(e)
	}
	s.db = nil
	if e = s.init(); e != nil {
		t.Fatal(e)
	}
	a := sendArgs{ID: v.ID}
	status, e := s.status(a, "test")
	if e != nil || !status.(map[string]bool)["needsPassword"] {
		t.Fatal(status, e)
	}
	a.Password = "wrong"
	if _, e = s.status(a, "test"); e == nil {
		t.Fatal("password")
	}
	a.Password = "example"
	status, e = s.status(a, "test")
	if e != nil {
		t.Fatal(e)
	}
	grant := status.(map[string]any)["grant"].(string)
	a.Grant = grant
	a.Password = ""
	if _, _, e = s.startDownload(v.ID, grant); e != sendMismatch {
		t.Fatal("partial download", e)
	}
	if _, e = s.part("owner", v.ID, 0, 4, strings.NewReader("abcd")); e != sendMismatch {
		t.Fatal("replay", e)
	}
	if _, e = s.part("owner", v.ID, 4, 4, strings.NewReader("efgh")); e != nil {
		t.Fatal(e)
	}
	if _, e = s.manage("owner", "finish", v.ID); e != nil {
		t.Fatal(e)
	}
	status, e = s.status(a, "test")
	if e != nil {
		t.Fatal(e)
	}
	data, _ := json.Marshal(status)
	if strings.Contains(string(data), "owner") || strings.Contains(string(data), "example") {
		t.Fatal("leaked private details")
	}
	if _, _, e = s.startDownload(v.ID, ""); e != denied {
		t.Fatal("unguarded download", e)
	}
	item, f, e := s.startDownload(v.ID, grant)
	if e != nil {
		t.Fatal(e)
	}
	if _, _, e = s.startDownload(v.ID, grant); e != sendGone {
		t.Fatal("concurrent limit", e)
	}
	f.Close()
	s.endDownload(item, false)
	r := httptest.NewRequest("POST", "/", strings.NewReader(url.Values{"id": {v.ID}, "grant": {grant}}.Encode()))
	r.Header.Set("Content-Type", "application/x-www-form-urlencoded")
	w := httptest.NewRecorder()
	if e = s.download(w, r); e != nil || w.Body.String() != "abcdefgh" || !strings.HasPrefix(w.Header().Get("Content-Disposition"), "attachment;") {
		t.Fatal(w.Body.String(), e)
	}
	if _, e = s.lookup(v.ID); e != sendGone {
		t.Fatal("exhausted", e)
	}
	if _, e = os.Stat(s.path(v.ID)); !os.IsNotExist(e) {
		t.Fatal("blob survived", e)
	}
}
func TestSendExpiry(t *testing.T) {
	s := newTestOutbox(t)
	for _, name := range []string{"..", "../../file", "C:\\private", "a\n", "nul.txt", "image\u202eexe"} {
		if validSendName(name) {
			t.Fatal(name)
		}
	}
	for _, a := range []sendArgs{{Name: "partial"}, {Name: "temporary", Hours: 1}, {Name: "permanent"}} {
		v, e := s.create("owner", a)
		if e != nil {
			t.Fatal(e)
		}
		if a.Name != "partial" {
			if _, e = s.manage("owner", "finish", v.ID); e != nil {
				t.Fatal(e)
			}
		}
	}
	s.cleanup(time.Now().Add(25 * time.Hour))
	items, e := s.list("owner")
	if e != nil || len(items) != 1 || items[0].Name != "permanent" {
		t.Fatal(items, e)
	}
	if _, e = s.manage("owner", "revoke", items[0].ID); e != nil {
		t.Fatal(e)
	}
	if _, e = s.lookup(items[0].ID); e != sendGone {
		t.Fatal("revoke", e)
	}
}
func TestSendAPIRoles(t *testing.T) {
	s := newTestOutbox(t)
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		_, password, ok := r.BasicAuth()
		if !ok || password != "test" || r.Method != "PROPFIND" {
			w.WriteHeader(401)
			return
		}
		w.WriteHeader(207)
	}))
	defer server.Close()
	old := davOrigin
	davOrigin = server.URL
	defer func() { davOrigin = old }()
	var id string
	post := func(op, user, password, body string, want error) *httptest.ResponseRecorder {
		t.Helper()
		r := httptest.NewRequest("POST", apiPrefix+"send/"+op, strings.NewReader(body))
		if user != "" {
			r.SetBasicAuth(user, password)
		}
		r.Header.Set("X-Space", "1")
		if op == "part" {
			r.Header.Set("X-Space-Send", id)
			r.Header.Set("X-Space-Offset", "0")
		}
		w := httptest.NewRecorder()
		if e := s.api(w, r, op); e != want {
			t.Fatalf("%s %s: got %v want %v", user, op, e, want)
		}
		return w
	}
	post("list", "absent", "test", "{}", denied)
	post("part", "owner", "wrong", "hello", unauth)
	post("list", "", "", "{}", unauth)
	post("create", "viewer", "test", `{"name":"new","size":5}`, denied)
	r := post("create", "owner", "test", `{"name":"new","size":5}`, nil)
	var item sendLink
	if e := json.Unmarshal(r.Body.Bytes(), &item); e != nil || item.ID == "" {
		t.Fatal(e)
	}
	id = item.ID
	body := `{"id":"` + id + `"}`
	post("part", "owner", "test", "hello", nil)
	post("finish", "owner", "test", body, nil)
	post("status", "", "", body, nil)
	if e := os.WriteFile("access.json", []byte(`{"owner":"newowner","spaces":[{"id":"common","name":"Общая","gib":1}]}`), 0600); e != nil {
		t.Fatal(e)
	}
	post("status", "", "", body, sendGone)
	if _, _, e := s.startDownload(id, ""); e != sendGone {
		t.Fatal(e)
	}
}
