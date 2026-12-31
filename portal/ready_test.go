package main

import (
	"bytes"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"os"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

const readyTestPath = "/Общая/Монтаж"
const readyTestConfig = `{"owner":"owner","spaces":[{"id":"fixture-id","name":"Общая","gib":2,"members":["writer"],"readers":["reader"]},{"id":"extra","name":"Вторая","gib":1,"members":["reader","outsider"]}]}`

func readyTestACL(t *testing.T, allow bool) *memberConfig {
	t.Helper()
	data := readyTestConfig
	if !allow {
		data = strings.Replace(data, `"readers":["reader"]`, `"readers":[]`, 1)
	}
	if err := os.WriteFile("access.json", []byte(data), 0600); err != nil {
		t.Fatal(err)
	}
	cfg, err := memberReadConfig()
	if err != nil {
		t.Fatal(err)
	}
	if err = refreshNoticeGrants(noticeDB, cfg); err != nil {
		t.Fatal(err)
	}
	return cfg
}

func setupReady(t *testing.T, list func(http.ResponseWriter, *http.Request)) quickFixture {
	t.Helper()
	memberFixtureStart(t)
	f := setupQuick(t)
	prevDB, prevDAV := noticeDB, davOrigin
	if err := initNotices(historyJournal.db); err != nil {
		t.Fatal(err)
	}
	readyTestACL(t, true)
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		_, password, ok := r.BasicAuth()
		if !ok || password != "test" || r.Method != "PROPFIND" {
			w.WriteHeader(401)
			return
		}
		if r.URL.Path == "/" {
			w.WriteHeader(207)
			return
		}
		list(w, r)
	}))
	davOrigin = srv.URL
	t.Cleanup(func() { srv.Close(); noticeDB, davOrigin = prevDB, prevDAV })
	return f
}

func readyPost(t *testing.T, h http.Handler, user, op string, body any, code int) string {
	t.Helper()
	data, err := json.Marshal(body)
	if err != nil {
		t.Fatal(err)
	}
	r := httptest.NewRequest("POST", "https://"+domain+apiPrefix+op, bytes.NewReader(data))
	r.Header.Set("X-Space", "1")
	r.Header.Set("X-Space-Language", "en")
	r.Header.Set("Content-Type", "application/json")
	if user != "" {
		r.SetBasicAuth(user, "test")
	}
	w := httptest.NewRecorder()
	h.ServeHTTP(w, r)
	if w.Code != code {
		t.Fatalf("%s, wanted %d got %d: %s", op, code, w.Code, w.Body.String())
	}
	return w.Body.String()
}

func readyXML(p, tag string) string {
	return strings.Replace(strings.Replace(fileXML(p, false), "4294967299", "3", 1), "</D:prop>", "<D:getetag>"+tag+"</D:getetag></D:prop>", 1)
}

func readyBody(p string, files ...map[string]any) map[string]any {
	if files == nil {
		files = []map[string]any{}
	}
	return map[string]any{"id": strings.Repeat("a", 32), "path": p, "members": []string{"reader"}, "files": files}
}

func TestReadySessionAndPermissions(t *testing.T) {
	var count atomic.Int32
	f := setupReady(t, func(w http.ResponseWriter, r *http.Request) {
		count.Add(1)
		fileMulti(w, fileXML("/Общая", true), readyXML(quickPath, `"6e6577"`))
	})
	root := map[string]any{"path": "/Общая"}
	readyPost(t, f, "", "ready-people", root, 401)
	readyPost(t, f, "reader", "ready-people", root, 403)
	readyPost(t, f, "outsider", "ready-people", root, 403)
	people := readyPost(t, f, "writer", "ready-people", root, 200)
	if !strings.Contains(people, `["owner","reader"]`) {
		t.Fatal(people)
	}

	session := strings.Repeat("a", 48)
	f.createOnly = true
	delete(f.files.files, quickPath)
	file := map[string]any{"path": quickPath, "session": session, "size": 3, "etag": nil}
	batch := readyBody("/Общая", file)
	readyPost(t, f, "reader", "ready-folder", batch, 403)
	batch["members"] = []string{"reader", "outsider"}
	readyPost(t, f, "writer", "ready-folder", batch, 403)
	batch["members"] = []string{"reader", "owner"}
	f.upload(session, "start", "", 200)
	f.upload(session, "chunk", "new", 200)
	got := readyPost(t, f, "writer", "ready-folder", batch, 409)
	if !strings.Contains(got, "not ready") || !strings.Contains(got, quickPath) {
		t.Fatal(got)
	}
	until := time.Now().Add(10 * time.Second)
	for f.upload(session, "finish", "", 202, 204) != 204 {
		if time.Now().After(until) {
			t.Fatal("publish timeout")
		}
		time.Sleep(20 * time.Millisecond)
	}
	readyPost(t, f, "owner", "ready-folder", readyBody("/Общая", file), 409)
	got = readyPost(t, f, "writer", "ready-folder", batch, 200)
	if !strings.Contains(got, `"recipients":2`) || !strings.Contains(got, `"bytes":3`) {
		t.Fatal(got)
	}
	if err := initNotices(noticeDB); err != nil {
		t.Fatal(err)
	}
	batch["members"] = []string{"owner", "reader"}
	readyPost(t, f, "writer", "ready-folder", batch, 200)
	batch["members"] = []string{"owner"}
	readyPost(t, f, "writer", "ready-folder", batch, 409)
	if count.Load() != 1 {
		t.Fatalf("expected 1 directory lookup, got %d", count.Load())
	}
	cfg := readyTestACL(t, true)
	check := func(user string, want int) {
		t.Helper()
		page, err := loadNotices(noticeDB, cfg, user, 1<<63-1)
		if err != nil {
			t.Fatal(err)
		}
		got := 0
		for _, x := range page.Items {
			if x.Kind == readyNotice {
				if x.Path != "/Общая" || !strings.Contains(x.Title, "writer") {
					t.Fatal(x)
				}
				got++
			}
		}
		if got != want {
			t.Fatalf("user %s: got %d, want %d", user, got, want)
		}
	}
	check("owner", 1)
	check("reader", 1)
	check("outsider", 0)
	check("writer", 0)
	readyPost(t, f, "reader", "notifications", map[string]string{"action": "mute", "mask": "32"}, 200)
	check("reader", 0)
	readyPost(t, f, "reader", "notifications", map[string]string{"action": "mute", "mask": "0"}, 200)
	check("reader", 1)
	cfg = readyTestACL(t, false)
	check("reader", 0)
	cfg = readyTestACL(t, true)
	check("reader", 0)
}

func TestReadySnapshot(t *testing.T) {
	const file = readyTestPath + "/clip.mp4"
	const empty = readyTestPath + "/empty"
	const tag = `"v1"`
	f := setupReady(t, func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == empty {
			fileMulti(w, fileXML(empty, true))
			return
		}
		fileMulti(w, fileXML(readyTestPath, true), fileXML(empty, true), readyXML(file, tag), readyXML(readyTestPath+"/later", tag))
	})
	one := map[string]any{"path": file, "size": 3, "etag": tag, "session": nil}
	batch := readyBody(readyTestPath, one)
	send := func(code int) { t.Helper(); readyPost(t, f, "writer", "ready-folder", batch, code) }
	batch["dirs"] = []string{empty, empty}
	send(400)
	batch["dirs"] = []string{readyTestPath + "/missing"}
	send(409)
	batch["dirs"] = []string{empty}
	one["size"] = 2
	send(409)
	one["size"] = 3
	one["etag"] = `"v2"`
	send(409)
	one["etag"] = "W/" + tag
	send(400)
	one["etag"] = tag
	one["path"] = "/Общая/Монтаж-old/clip.mp4"
	send(400)
	one["path"] = readyTestPath + "/../clip.mp4"
	send(400)
	one["path"] = file
	batch["members"] = []string{"reader", "reader"}
	send(400)
	batch["members"] = []string{"reader", "owner"}
	if _, err := noticeDB.Exec("DELETE FROM notice_grants WHERE login='reader' AND space='fixture-id'"); err != nil {
		t.Fatal(err)
	}
	send(502)
	var n int
	if err := noticeDB.QueryRow("SELECT count(*) FROM notices WHERE kind=32").Scan(&n); err != nil || n != 0 {
		t.Fatal("partial delivery", n, err)
	}
	readyTestACL(t, true)
	send(200)
	batch = readyBody(empty)
	batch["id"] = strings.Repeat("b", 32)
	send(200)
}

func TestReadyRevokeDuringCheck(t *testing.T) {
	f := setupReady(t, func(w http.ResponseWriter, r *http.Request) {
		if err := os.WriteFile("access.json", []byte(strings.Replace(readyTestConfig, `"readers":["reader"]`, `"readers":[]`, 1)), 0600); err != nil {
			t.Error(err)
		}
		fileMulti(w, fileXML(readyTestPath, true))
	})
	readyPost(t, f, "writer", "ready-folder", readyBody(readyTestPath), 403)
	var n int
	if err := noticeDB.QueryRow("SELECT count(*) FROM ready_receipts").Scan(&n); err != nil || n != 0 {
		t.Fatal(n, err)
	}
}

func TestReadyLargeDirectory(t *testing.T) {
	const tag = `"test-tag"`
	const n = 10000
	var calls atomic.Int32
	paths := make([]string, n)
	files := make([]map[string]any, n)
	for i := range paths {
		paths[i] = fmt.Sprintf("%s/%05d.bin", readyTestPath, i)
		files[i] = map[string]any{"path": paths[i], "size": 3, "etag": tag}
	}
	f := setupReady(t, func(w http.ResponseWriter, r *http.Request) {
		calls.Add(1)
		if r.URL.Path != readyTestPath || r.Header.Get("Depth") != "1" {
			t.Errorf("unexpected DAV request %v", r.URL)
		}
		w.WriteHeader(207)
		fmt.Fprint(w, "<D:multistatus xmlns:D=\"DAV:\">", fileXML(readyTestPath, true))
		for _, p := range paths {
			fmt.Fprint(w, readyXML(p, tag))
		}
		fmt.Fprint(w, "</D:multistatus>")
	})
	batch := readyBody(readyTestPath, files...)
	got := readyPost(t, f, "writer", "ready-folder", batch, 200)
	if calls.Load() != 1 || !strings.Contains(got, `"count":10000`) {
		t.Fatal(calls.Load(), got)
	}
	batch["files"] = append(files, files[0])
	readyPost(t, f, "writer", "ready-folder", batch, 400)
}

func TestReadyFortyReaders(t *testing.T) {
	const file = readyTestPath + "/asset.bin"
	const tag = "\"v1\""
	f := setupReady(t, func(w http.ResponseWriter, r *http.Request) {
		fileMulti(w, fileXML(readyTestPath, true), readyXML(file, tag))
	})
	old := live
	live = newLive()
	defer func() { live = old }()
	cfg, err := memberReadConfig()
	if err != nil {
		t.Fatal(err)
	}
	members := make([]string, 40)
	roots := scopeSet{"Общая": true}
	for i := range members {
		user := fmt.Sprintf("reader%02d", i)
		members[i] = user
		policies[user] = accountInfo{expiry: time.Now().Add(time.Hour)}
		live.touch(user, roots)
	}
	cfg.Spaces[0].Readers = members
	if err := cfg.plan(); err != nil {
		t.Fatal(err)
	}
	data, err := json.Marshal(cfg)
	if err != nil {
		t.Fatal(err)
	}
	if err = os.WriteFile("access.json", data, 0600); err != nil {
		t.Fatal(err)
	}
	if err = refreshNoticeGrants(noticeDB, cfg); err != nil {
		t.Fatal(err)
	}
	srv := httptest.NewServer(f)
	defer srv.Close()
	client := srv.Client()
	client.Timeout = 12 * time.Second
	cursor := live.cursor(liveWatch{roots: roots, eco: true})
	fetch := func(user, op string, reply any) error {
		r, err := http.NewRequestWithContext(t.Context(), "GET", srv.URL+apiPrefix+op, nil)
		if err != nil {
			return err
		}
		r.Host = domain
		r.SetBasicAuth(user, "test")
		r.Header.Set("X-Space-Language", "en")
		r.Header.Set("X-Space-Compact", "1")
		r.Header.Set("X-Space-Eco", "1")
		resp, err := client.Do(r)
		if err != nil {
			return err
		}
		defer resp.Body.Close()
		if resp.StatusCode != 200 {
			return fmt.Errorf("%s %s: %s", user, op, resp.Status)
		}
		return json.NewDecoder(resp.Body).Decode(reply)
	}
	result := make(chan error, len(members))
	for _, user := range members {
		go func() {
			var events liveReply
			if err := fetch(user, "events?live=1&since="+cursor, &events); err != nil {
				result <- err
				return
			}
			if len(events.Items) != 1 || events.Items[0].Path != file {
				result <- fmt.Errorf("file event missing for %s", user)
				return
			}
			var page noticePage
			if err := fetch(user, "notifications", &page); err != nil {
				result <- err
				return
			}
			if len(page.Items) != 1 || page.Items[0].Kind != readyNotice || page.Items[0].Path != readyTestPath ||
				page.Items[0].Title != "Folder ready · writer" || page.Items[0].Detail != "Монтаж · 1" {
				result <- fmt.Errorf("folder notice missing for %s", user)
				return
			}
			result <- nil
		}()
	}
	deadline := time.Now().Add(8 * time.Second)
	for {
		live.Lock()
		active := len(live.waiting)
		live.Unlock()
		if active == len(members) {
			break
		}
		if time.Now().After(deadline) {
			t.Fatalf("only %d of %d active event subscriptions", active, len(members))
		}
		time.Sleep(10 * time.Millisecond)
	}
	batch := readyBody(readyTestPath, map[string]any{"path": file, "size": 3, "etag": tag})
	batch["members"] = members
	readyPost(t, f, "writer", "ready-folder", batch, 200)
	readyPost(t, f, "writer", "ready-folder", batch, 200)
	var sent int
	if err := noticeDB.QueryRow("SELECT count(*) FROM notices WHERE kind=32").Scan(&sent); err != nil || sent != len(members) {
		t.Fatal("delivery count", sent, err)
	}
	start := time.Now()
	live.push("writer", "create", file, "", 3)
	for range members {
		if err := <-result; err != nil {
			t.Error(err)
		}
	}
	t.Logf("40 concurrent Eco readers received the file event and fetched folder-ready summaries in %v", time.Since(start))
}
