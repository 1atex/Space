package main

import (
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strings"
	"testing"
	"time"
)

func searchFixture(t *testing.T, fn http.HandlerFunc) {
	t.Helper()
	wsFixture(t)
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		user, p, ok := r.BasicAuth()
		if !ok || user != "user1" || p != "mock" || r.Method != "PROPFIND" || r.Header.Get("Depth") != "1" {
			t.Error("unexpected DAV request")
			w.WriteHeader(401)
			return
		}
		fn(w, r)
	}))
	old := davOrigin
	davOrigin = srv.URL
	t.Cleanup(func() { davOrigin = old; srv.Close() })
}

func runSearch(t *testing.T, who, q, cursor string, want int) searchReply {
	t.Helper()
	w := httptest.NewRecorder()
	r := httptest.NewRequest("GET", apiPrefix+"search?q="+url.QueryEscape(q)+"&cursor="+url.QueryEscape(cursor), nil)
	if e := searchAPI(w, r, credentials{u: who, p: "mock"}); e != nil {
		fail(w, r, e)
	}
	if w.Code != want {
		t.Fatalf("status %d expected %d, %s", w.Code, want, w.Body.String())
	}
	var reply searchReply
	if e := json.Unmarshal(w.Body.Bytes(), &reply); e != nil {
		t.Fatal(e)
	}
	return reply
}

func TestSearchRootsAndNested(t *testing.T) {
	searchFixture(t, func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/":
			fileMulti(w, fileXML("/Общая", true), fileXML("/Участник 2", true), fileXML("/Участник 1", true))
		case "/Общая":
			fileMulti(w, fileXML("/Общая/Тёплый май", true), fileXML("/Общая/.space-май.part", false), fileXML("/Участник 2/Май.png", false))
		case "/Общая/Тёплый май":
			fileMulti(w, fileXML("/Общая/Тёплый май/Май #1 + .zip", false), fileXML("/Общая/Тёплый май/июнь", false))
		case "/Участник 1":
			fileMulti(w, fileXML("/Участник 1/май.mov", false))
		default:
			t.Errorf("queried private or unknown folder %s", r.URL.Path)
			w.WriteHeader(403)
		}
	})
	for _, q := range []string{"", "а", "x/y", strings.Repeat("x", 121)} {
		runSearch(t, "user1", q, "", 400)
	}
	got := runSearch(t, "user1", " МАЙ ", "", 200)
	if len(got.Items) != 3 || got.Cursor != "" || got.Partial || !got.Items[0].Dir || got.Items[2].Path != "/Общая/Тёплый май/Май #1 + .zip" || got.Items[2].Size != 4294967299 {
		t.Fatal(got)
	}
	got = runSearch(t, "user1", "участник", "", 200)
	if len(got.Items) != 1 || got.Items[0].Name != "Участник 1" {
		t.Fatal(got)
	}
}

func TestSearchCursor(t *testing.T) {
	searchFixture(t, func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/" {
			fileMulti(w, fileXML("/Общая", true))
			return
		}
		entries := []string{}
		for i := 0; i < searchPage+2; i++ {
			entries = append(entries, fileXML(fmt.Sprintf("/Общая/frame%03d.txt", i), false))
		}
		fileMulti(w, entries...)
	})
	a := runSearch(t, "user1", "Frame", "", 200)
	if a.Cursor == "" || len(a.Items) != searchPage || a.Partial {
		t.Fatal(a)
	}
	runSearch(t, "user2", "Frame", a.Cursor, 410)
	runSearch(t, "user1", "Other", a.Cursor, 410)
	b := runSearch(t, "user1", "frame", a.Cursor, 200)
	if len(b.Items) != 2 || b.Cursor != "" || b.Items[0].Name != "frame064.txt" {
		t.Fatal(b)
	}
	runSearch(t, "user1", "frame", a.Cursor, 410)
	a = runSearch(t, "user1", "frame", "", 200)
	notifyChange()
	runSearch(t, "user1", "frame", a.Cursor, 410)
}

func TestSearchLimits(t *testing.T) {
	b := searchBook{pending: map[string]*searchWalk{}, active: map[string]bool{}}
	s, err := b.start("a", "foo", "", 0)
	if err != nil {
		t.Fatal(err)
	}
	if _, err = b.start("a", "foo", "", 0); err != slow {
		t.Fatal("overlap")
	}
	id := b.save(s)
	b.release("a")
	s.expires = time.Now().Add(-1 * time.Second)
	if _, err = b.start("a", "foo", id, 0); err != searchRestart {
		t.Fatal("expired cursor")
	}
	for i := 0; i < 200; i++ {
		b.save(&searchWalk{user: fmt.Sprint(i % 40)})
	}
	if len(b.pending) > 64 {
		t.Fatal("unbounded search cursors")
	}
}

func TestSearchRejectChangedPolicy(t *testing.T) {
	searchFixture(t, func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/" {
			fileMulti(w, fileXML("/Общая", true))
			return
		}
		notifyChange()
		fileMulti(w, fileXML("/Общая/secret.txt", false))
	})
	runSearch(t, "user1", "secret", "", 410)
}

func TestSearchAPIAuthentication(t *testing.T) {
	wsFixture(t)
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		user, p, ok := r.BasicAuth()
		if !ok || user != "user1" || p != "mock" {
			w.WriteHeader(401)
			return
		}
		if r.Method != "PROPFIND" {
			t.Error("unexpected method")
			w.WriteHeader(405)
			return
		}
		switch r.URL.Path {
		case "/":
			fileMulti(w, fileXML("/Общая", true))
		case "/Общая":
			fileMulti(w, fileXML("/Общая/voice.flac", false))
		default:
			w.WriteHeader(404)
		}
	}))
	old := davOrigin
	davOrigin = srv.URL
	t.Cleanup(func() { davOrigin = old; srv.Close() })
	sid := token()
	authMu.Lock()
	sessions[sid] = credentials{u: "user1", p: "mock", until: time.Now().Add(time.Minute)}
	authMu.Unlock()
	t.Cleanup(func() { authMu.Lock(); delete(sessions, sid); authMu.Unlock() })
	for _, tc := range []struct {
		password string
		cookie   bool
		want     int
	}{
		{"", false, 401}, {"wrong", false, 401}, {"wrong", true, 401}, {"mock", false, 200}, {"", true, 200},
	} {
		r := httptest.NewRequest("GET", apiPrefix+"search?q=flac", nil)
		if tc.password != "" {
			r.SetBasicAuth("user1", tc.password)
		}
		if tc.cookie {
			r.AddCookie(&http.Cookie{Name: cookieName, Value: sid})
		}
		w := httptest.NewRecorder()
		if e := handleAPI(w, r); e != nil {
			fail(w, r, e)
		}
		if w.Code != tc.want || strings.Contains(w.Body.String(), "voice.flac") != (tc.want == 200) {
			t.Fatalf("expected %d, got %d %s", tc.want, w.Code, w.Body.String())
		}
	}
}
