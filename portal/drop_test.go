package main

import (
	"bytes"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

func dropSetup(t *testing.T) (*dropStore, string) {
	t.Helper()
	t.Chdir(t.TempDir())
	if err := os.Mkdir("secrets", 0700); err != nil {
		t.Fatal(err)
	}
	t.Setenv("SPACE_SPOOL_MAX_BYTES", "137438953472")
	s := &dropStore{dir: t.TempDir(), inbox: func(id string) (memberSpace, error) {
		if id != "project" {
			return memberSpace{}, bad
		}
		return memberSpace{ID: "inbox", Name: "Съёмка · Входящие", GiB: 12}, nil
	}}
	a, e := s.manage("drop-create", "POST", map[string]any{"workspaceId": "project", "days": 7, "gib": 10})
	if e != nil {
		t.Fatal(e)
	}
	old := guestDrops
	guestDrops = s
	t.Cleanup(func() {
		deadline := time.Now().Add(4 * time.Second)
		for len(s.workers) > 0 && time.Now().Before(deadline) {
			time.Sleep(10 * time.Millisecond)
		}
		guestDrops = old
		s.db.Close()
	})
	return s, a.(map[string]any)["id"].(string)
}
func dropPost(link, op, id string, body string, offset int64) (int, map[string]any) {
	req := httptest.NewRequest("POST", apiPrefix+"inbox/"+op, strings.NewReader(body))
	req.Header.Set("X-Space", "1")
	req.Header.Set("X-Space-Drop", link)
	req.Header.Set("X-Space-Upload", id)
	req.Header.Set("X-Space-Offset", fmt.Sprint(offset))
	rr := httptest.NewRecorder()
	dropPublic(rr, req)
	var m map[string]any
	json.Unmarshal(rr.Body.Bytes(), &m)
	return rr.Code, m
}
func TestDropReservations(t *testing.T) {
	s, l := dropSetup(t)
	code, v := dropPost(l, "inspect", "", "", 0)
	if code != 200 || v["name"] != "Съёмка" || len(v) != 3 {
		t.Fatal(code, v)
	}
	for _, name := range []string{"..", "folder/file", "a\\b", "NUL", "abc:foo", ".space-x.part", "foo ", "<bad>"} {
		data, _ := json.Marshal(map[string]any{"name": name, "size": 1000})
		if n, _ := dropPost(l, "start", "", string(data), 0); n != 400 {
			t.Fatalf("invalid filename %s accepted (%d)", name, n)
		}
	}
	var ok atomic.Int32
	var wg sync.WaitGroup
	for i := 0; i < 8; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			n, _ := dropPost(l, "start", "", "{\"name\":\"video.mov\",\"size\":5368709120}", 0)
			if n == 200 {
				ok.Add(1)
			} else if n != 507 {
				t.Errorf("reservation HTTP %d", n)
			}
		}()
	}
	wg.Wait()
	if ok.Load() != 2 {
		t.Fatalf("reserved more than quota %d", ok.Load())
	}
	s.cleanup(time.Now().Add(time.Hour * 2))
	n, _ := dropPost(l, "start", "", "{\"name\":\"x\",\"size\":5}", 0)
	if n != 200 {
		t.Fatal("expired reservations not released", n)
	}
	if _, e := s.manage("drop-revoke", "POST", map[string]any{"id": l}); e != nil {
		t.Fatal(e)
	}
	if n, _ := dropPost(l, "inspect", "", "", 0); n != 410 {
		t.Fatal("revoked link")
	}
	s.cleanup(time.Now())
}
func TestDropIsolation(t *testing.T) {
	s, l := dropSetup(t)
	a, _ := s.manage("drop-create", "POST", map[string]any{"workspaceId": "project", "days": 1, "gib": 1})
	other := a.(map[string]any)["id"].(string)
	_, x := dropPost(l, "start", "", "{\"name\":\"x\",\"size\":6}", 0)
	id := x["upload"].(string)
	for _, op := range []string{"read", "list", "part", "cancel", "finish"} {
		if n, _ := dropPost(other, op, id, "abc", 0); n != 410 {
			t.Fatal(op, n)
		}
	}
	for _, op := range []string{"list", "read", "download"} {
		if n, _ := dropPost(l, op, id, "", 0); n != 400 {
			t.Fatal("public API must not serve files")
		}
	}
	if n, _ := dropPost(l, "part", id, "abc", 0); n != 200 {
		t.Fatal(n)
	}
	if n, _ := dropPost(l, "finish", id, "", 0); n != 409 {
		t.Fatal("partial publication")
	}
	if n, _ := dropPost(l, "part", id, "def", 0); n != 200 {
		t.Fatal(n)
	}
	if n, _ := dropPost(l, "part", id, "ghi", 3); n != 200 {
		t.Fatal(n)
	}
	if b, e := os.ReadFile(s.file(id)); e != nil || string(b) != "abcghi" {
		t.Fatal("replayed part corrupted data")
	}
	if n, _ := dropPost(l, "cancel", id, "", 0); n != 200 {
		t.Fatal(n)
	}
	if _, e := os.Stat(s.file(id)); !os.IsNotExist(e) {
		t.Fatal("staging data retained")
	}
	if n, _ := dropPost(l, "finish", id, "", 0); n != 410 {
		t.Fatal("cancelled session reusable")
	}
}
func TestDropPublishing(t *testing.T) {
	for _, revoke := range []bool{false, true} {
		t.Run(fmt.Sprint("revoke=", revoke), func(t *testing.T) {
			j := historyFixture(t)
			s, l := dropSetup(t)
			if e := os.WriteFile("secrets/admin", []byte("fixture"), 0600); e != nil {
				t.Fatal(e)
			}
			var removed, moved, deleted atomic.Bool
			started := make(chan struct{}, 1)
			release := make(chan struct{})
			t.Setenv("SPACE_MANAGED_MARK", "Fixture")
			server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				p := r.URL.Path
				switch {
				case p == "/token":
					io.WriteString(w, "{\"access_token\":\"test-only\"}")
				case p == "/folders/inbox":
					io.WriteString(w, "{\"description\":\"Fixture\",\"mapped_path\":\"/srv/sftpgo/data/spaces/inbox\"}")
				case p == "/users" && r.Method == "POST":
					b, _ := io.ReadAll(r.Body)
					if !bytes.Contains(b, []byte("sdguest_")) || bytes.Contains(b, []byte("overwrite")) || bytes.Contains(b, []byte("download")) {
						t.Errorf("writer permissions")
					}
					w.WriteHeader(201)
				case strings.HasPrefix(p, "/users/sdguest_") && r.Method == "DELETE":
					removed.Store(true)
				case p == "/logout":
				case strings.HasPrefix(p, "/Inbox/.space-"):
					user, password, _ := r.BasicAuth()
					if !strings.HasPrefix(user, "sdguest_") || len(password) < 64 {
						t.Error("wrong writer")
					}
					switch r.Method {
					case "PUT":
						data, _ := io.ReadAll(r.Body)
						if string(data) != "upload" {
							t.Error("incorrect bytes")
						}
						started <- struct{}{}
						<-release
						w.WriteHeader(201)
					case "MOVE":
						if r.Header.Get("Overwrite") != "F" || !strings.HasSuffix(r.Header.Get("Destination"), "upload.txt") {
							t.Error("invalid destination")
						}
						moved.Store(true)
						w.WriteHeader(204)
					case "DELETE":
						deleted.Store(true)
						w.WriteHeader(204)
					default:
						t.Error(r.Method)
					}
				default:
					t.Error(r.Method, p)
					w.WriteHeader(404)
				}
			}))
			defer server.Close()
			var once sync.Once
			unblock := func() { once.Do(func() { close(release) }) }
			defer unblock()
			old := davOrigin
			davOrigin = server.URL
			t.Cleanup(func() { davOrigin = old })
			t.Setenv("SPACE_API", server.URL)
			_, x := dropPost(l, "start", "", "{\"name\":\"upload.txt\",\"size\":6}", 0)
			id := x["upload"].(string)
			if n, _ := dropPost(l, "part", id, "upload", 0); n != 200 {
				t.Fatal(n)
			}
			if n, _ := dropPost(l, "finish", id, "", 0); n != 202 {
				t.Fatal(n)
			}
			select {
			case <-started:
			case <-time.After(5 * time.Second):
				t.Fatal("writer timeout")
			}
			if revoke {
				if _, e := s.manage("drop-revoke", "POST", map[string]any{"id": l}); e != nil {
					t.Fatal(e)
				}
			}
			unblock()
			deadline := time.Now().Add(5 * time.Second)
			for len(s.workers) > 0 && time.Now().Before(deadline) {
				time.Sleep(10 * time.Millisecond)
			}
			if moved.Load() == revoke || deleted.Load() != revoke || !removed.Load() {
				t.Fatal("commit or cleanup failed")
			}
			if !revoke {
				if n, x := dropPost(l, "finish", id, "", 0); n != 200 || x["done"] != true {
					t.Fatal("receipt missing", n, x)
				}
				h, e := j.list("", false)
				if e != nil || len(h.(map[string]any)["items"].([]historyRow)) != 1 {
					t.Fatal("missing history")
				}
			}
		})
	}
}
