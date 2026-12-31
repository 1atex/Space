package main

import (
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"path"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"testing"
	"time"
)

func historyFixture(t *testing.T) *journal {
	t.Helper()
	root := t.TempDir()
	t.Setenv("SPACE_HISTORY_BYTES", "10485760")
	t.Setenv("SPACE_HISTORY_DAYS", "30")
	j, e := openHistory(root)
	if e != nil {
		t.Fatal(e)
	}
	previous := historyJournal
	historyJournal = j
	j.space = func(u, p string) (string, error) { return "fixture-id", nil }
	t.Cleanup(func() { j.db.Close(); historyJournal = previous })
	return j
}

type historyDAVFS struct {
	mu    sync.Mutex
	files map[string]string
}

const collection = "<test-dir>"

func (fs *historyDAVFS) serve(w http.ResponseWriter, r *http.Request) {
	fs.mu.Lock()
	defer fs.mu.Unlock()
	p := r.URL.Path
	value, ok := fs.files[p]
	switch r.Method {
	case "HEAD":
		if !ok {
			w.WriteHeader(404)
			return
		}
		w.Header().Set("ETag", strconv.Quote(value))
		w.Header().Set("Content-Length", strconv.Itoa(len(value)))
		w.WriteHeader(200)
	case "PROPFIND":
		if !ok {
			w.WriteHeader(404)
			return
		}
		entries := []string{}
		for file, b := range fs.files {
			if file == p || r.Header.Get("Depth") == "1" && path.Dir(file) == p {
				entries = append(entries, strings.ReplaceAll(fileXML(file, b == collection), "4294967299", strconv.Itoa(len(b))))
			}
		}
		fileMulti(w, entries...)
	case "GET":
		if !ok {
			w.WriteHeader(404)
			return
		}
		io.WriteString(w, value)
	case "PUT":
		b, e := io.ReadAll(r.Body)
		if e != nil || int64(len(b)) != r.ContentLength {
			w.WriteHeader(400)
			return
		}
		fs.files[p] = string(b)
		w.WriteHeader(201)
	case "MKCOL":
		if ok {
			w.WriteHeader(405)
			return
		}
		fs.files[p] = collection
		w.WriteHeader(201)
	case "DELETE", "MOVE":
		if !ok {
			w.WriteHeader(404)
			return
		}
		dst, _ := url.Parse(r.Header.Get("Destination"))
		if _, exists := fs.files[dst.Path]; exists && r.Header.Get("Overwrite") == "F" {
			w.WriteHeader(412)
			return
		}
		for name, b := range fs.files {
			if name == p || strings.HasPrefix(name, p+"/") {
				if r.Method == "MOVE" {
					fs.files[dst.Path+strings.TrimPrefix(name, p)] = b
				}
				delete(fs.files, name)
			}
		}
		w.WriteHeader(204)
	default:
		w.WriteHeader(400)
	}
}
func historySetup(t *testing.T) (*journal, *historyDAVFS) {
	j := historyFixture(t)
	fs := &historyDAVFS{files: map[string]string{"/": collection, "/Общая": collection}}
	fileServer(t, fs.serve)
	rightsMu.Lock()
	original := policies
	policies = map[string]accountInfo{"fixture": {Owner: true, expiry: time.Now().Add(time.Hour)}}
	rightsMu.Unlock()
	t.Cleanup(func() { rightsMu.Lock(); policies = original; rightsMu.Unlock() })
	return j, fs
}
func historyCall(t *testing.T, op, id string, want int) map[string]any {
	t.Helper()
	method := "GET"
	if id != "" {
		method = "POST"
	}
	r := httptest.NewRequest(method, "/_space/api/"+op, nil)
	w := httptest.NewRecorder()
	e := historyAPI(w, r, credentials{u: "fixture", p: "test"}, op, map[string]any{"id": id})
	if e != nil {
		fail(w, r, e)
	}
	if w.Code != want {
		t.Fatalf("%s got %d want %d %v", op, w.Code, want, w.Body.String())
	}
	result := map[string]any{}
	if e = json.Unmarshal(w.Body.Bytes(), &result); e != nil {
		t.Fatal(e)
	}
	return result
}
func delBrowser(t *testing.T, p string, expect int) {
	t.Helper()
	w := httptest.NewRecorder()
	r := httptest.NewRequest("POST", "/_space/api/delete", nil)
	if e := files(w, r, "delete", credentials{u: "fixture", p: "test"}, map[string]any{"path": p}); e != nil {
		fail(w, r, e)
	}
	if w.Code != expect {
		t.Fatalf("delete: %d != %d (%s)", w.Code, expect, w.Body.String())
	}
}
func TestHistoryArchiveRestoreTree(t *testing.T) {
	j, fs := historySetup(t)
	p := "/Общая/Данные + 100% & #"
	fs.files[p] = collection
	fs.files[p+"/sub"] = collection
	fs.files[p+"/empty"] = ""
	fs.files[p+"/sub/data"] = "previous"
	delBrowser(t, p, 200)
	if _, ok := fs.files[p]; ok {
		t.Fatal("not deleted")
	}
	result := historyCall(t, "trash", "", 200)
	row := result["items"].([]any)[0].(map[string]any)
	if row["path"] != p || row["size"] != float64(8) || row["username"] != "fixture" || row["canRestore"] != true || row["dir"] != true || row["action"] != "delete" {
		t.Fatal(row)
	}
	id := row["id"].(string)
	previous := j.space
	j.space = func(string, string) (string, error) { return "different", nil }
	historyCall(t, "restore", id, 403)
	j.space = previous
	fs.files[p] = "newer"
	if got := historyCall(t, "restore", id, 200)["path"]; got != p+" (восстановлено)" {
		t.Fatal(got)
	}
	if fs.files[p] != "newer" || fs.files[p+" (восстановлено)/sub/data"] != "previous" {
		t.Fatal(fs.files)
	}
	if _, ok := fs.files[p+" (восстановлено)/empty"]; !ok {
		t.Fatal("missing empty file")
	}
	historyCall(t, "restore", id, 404)
	if got := historyCall(t, "trash", "", 200); len(got["items"].([]any)) != 0 || got["usedBytes"] != float64(0) {
		t.Fatal(got)
	}
	if a := historyCall(t, "history", "", 200)["items"].([]any); len(a) != 2 || a[0].(map[string]any)["action"] != "restore" {
		t.Fatal(a)
	}
}
func TestHistoryVersionViaTransferAndDAV(t *testing.T) {
	j, fs := historySetup(t)
	_, h := updateFixture(t)
	const p = "/Общая/a.txt"
	fs.files[p] = "0"
	r := httptest.NewRequest("PUT", p, strings.NewReader("1"))
	r.SetBasicAuth("fixture", "test")
	releaseRequest(t, h, r, 201)
	done, status := beginPublish(context.Background(), "fixture", p, r.Header.Get("Authorization"), "abc", true, 1)
	if status != 200 {
		t.Fatal(status)
	}
	fs.files[p] = "2"
	done(true)
	items := historyCall(t, "history", "", 200)["items"].([]any)
	if len(items) != 2 {
		t.Fatal(items)
	}
	for i, item := range items {
		v := item.(map[string]any)
		if v["action"] != "replace" || v["path"] != p || v["canRestore"] != true {
			t.Fatal(v)
		}
		restored := historyCall(t, "restore", v["id"].(string), 200)["path"].(string)
		if fs.files[restored] != strconv.Itoa(1-i) || fs.files[p] != "2" {
			t.Fatal(fs.files)
		}
	}
	del := httptest.NewRequest("DELETE", p, nil)
	del.SetBasicAuth("fixture", "test")
	releaseRequest(t, h, del, 204)
	if _, ok := fs.files[p]; ok {
		t.Fatal("not deleted")
	}
	id := historyCall(t, "trash", "", 200)["items"].([]any)[0].(map[string]any)["id"].(string)
	historyCall(t, "purge", id, 200)
	historyCall(t, "restore", id, 404)
	if n, _ := j.usage(); n != 0 {
		t.Fatal(n)
	}
}
func TestHistoryProtectsOriginal(t *testing.T) {
	j, fs := historySetup(t)
	p := "/Общая/a"
	fs.files[p] = "valuable"
	j.limit = 100
	delBrowser(t, p, 507)
	if fs.files[p] != "valuable" || j.reserved != 0 {
		t.Fatal(fs.files, j.reserved)
	}
	j.limit = 100000
	delBrowser(t, p, 200)
	v, e := j.acquire("1")
	if e != nil {
		t.Fatal(e)
	}
	historyCall(t, "purge", v.ID, 423)
	j.release(v.ID)
	archive := filepath.Join(j.dir, v.archive)
	if e = os.WriteFile(archive, []byte("broken"), 0600); e != nil {
		t.Fatal(e)
	}
	historyCall(t, "restore", v.ID, 409)
	rightsMu.Lock()
	policies["fixture"] = accountInfo{Owner: false, expiry: time.Now().Add(time.Hour)}
	rightsMu.Unlock()
	historyCall(t, "history", "", 403)
	historyCall(t, "restore", v.ID, 403)
	historyCall(t, "purge", v.ID, 403)
	if e = j.expire(time.Now().Add(31 * 24 * time.Hour)); e != nil {
		t.Fatal(e)
	}
	if _, e = os.Stat(archive); !os.IsNotExist(e) {
		t.Fatal("not expired")
	}
}
func TestHistoryRestartAndCursor(t *testing.T) {
	j := historyFixture(t)
	for i := 0; i < 101; i++ {
		v := historyRow{Path: fmt.Sprintf("/folder/%d", i), User: "fixture", Action: "create"}
		if e := j.stage(&v); e != nil {
			t.Fatal(e)
		}
		j.finish(&v, true, false)
	}
	a, e := j.list("", false)
	if e != nil {
		t.Fatal(e)
	}
	next := a.(map[string]any)["next"].(string)
	b, e := j.list(next, false)
	if e != nil || len(b.(map[string]any)["items"].([]historyRow)) != 1 {
		t.Fatal(e, b)
	}
	v := historyRow{Path: "/folder/lost", User: "fixture", Action: "delete", archive: token() + ".tar"}
	if e = j.stage(&v); e != nil {
		t.Fatal(e)
	}
	if e = j.db.Close(); e != nil {
		t.Fatal(e)
	}
	reopened, e := openHistory(filepath.Dir(j.dir))
	if e != nil {
		t.Fatal(e)
	}
	defer reopened.db.Close()
	after, e := reopened.acquire(v.ID)
	if e != nil || after.Action != "snapshot" {
		t.Fatal(e, after)
	}
}
func TestHistorySubtreeLock(t *testing.T) {
	lock, e := historyReadLock(context.Background(), "/drive/project/data")
	if e != nil {
		t.Fatal(e)
	}
	defer lock()
	ctx, cancel := context.WithTimeout(context.Background(), time.Millisecond*10)
	defer cancel()
	if _, e := lockPaths(ctx, false, "/drive/project"); e == nil {
		t.Fatal("writer accepted")
	}
	sibling, e := lockPaths(context.Background(), false, "/drive/project2")
	if e != nil {
		t.Fatal(e)
	}
	sibling()
}
