package main

import (
	"encoding/base64"
	"fmt"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strconv"
	"strings"
	"testing"
	"time"

	"space/transfer"
)

func TestGuardedReplaceViaRename(t *testing.T) {
	_, fs := historySetup(t)
	_, h := updateFixture(t)
	const src = "/Общая/save.tmp"
	const dst = "/Общая/design.txt"
	fs.files[src] = "tmp"
	fs.files[dst] = "new"
	move := func(base string, want int) {
		r := httptest.NewRequest("MOVE", (&url.URL{Path: src}).EscapedPath(), nil)
		r.SetBasicAuth("fixture", "test")
		r.Header.Set("Destination", (&url.URL{Path: dst}).EscapedPath())
		r.Header.Set("X-Space-Base", base64.RawURLEncoding.EncodeToString([]byte(strconv.Quote(base))))
		r.Header.Set("X-Space-Replace", "1")
		r.Header.Set("Overwrite", "F")
		releaseRequest(t, h, r, want)
	}
	move("old", 412)
	if fs.files[dst] != "new" || fs.files[src] != "tmp" {
		t.Fatal(fs.files)
	}
	move("new", 204)
	if fs.files[dst] != "tmp" {
		t.Fatal(fs.files)
	}
}
func TestSmallUploadCreatesLiveEvent(t *testing.T) {
	_, fs := historySetup(t)
	_, h := updateFixture(t)
	const src = "/Общая/.space-test.part"
	const dst = "/Общая/plain.txt"
	fs.files[src] = "data"
	r := httptest.NewRequest("MOVE", (&url.URL{Path: src}).EscapedPath(), nil)
	r.SetBasicAuth("fixture", "test")
	r.Header.Set("Destination", (&url.URL{Path: dst}).EscapedPath())
	r.Header.Set("Overwrite", "F")
	releaseRequest(t, h, r, 204)
	live.Lock()
	defer live.Unlock()
	items := live.snapshot(liveWatch{roots: scopeSet{"Общая": true}}).Items
	if len(items) == 0 || items[0].Action != "create" || items[0].Path != dst {
		t.Fatal("missing event")
	}
}

func TestGuardedEdits(t *testing.T) {
	_, fs := historySetup(t)
	const p = "/Общая/photo.txt"
	fs.files[p] = "old"
	fs.files["/Общая/"] = collection
	dir := t.TempDir()
	restart := func() http.Handler {
		h := transfer.New(davOrigin, dir, nil)
		h.(transfer.Publisher).SetPublishHook(beginPublish)
		return h
	}
	h := restart()
	enc := func(s string) string { return base64.RawURLEncoding.EncodeToString([]byte(s)) }
	call := func(id int, op, base, content string, expect int) http.Header {
		t.Helper()
		r := httptest.NewRequest("POST", "/_space/upload/v2/"+op, strings.NewReader(content))
		r.SetBasicAuth("fixture", "test")
		r.Header.Set("X-Space-Session", fmt.Sprintf("%048x", id))
		r.Header.Set("X-Space-Size", "3")
		r.Header.Set("X-Space-Offset", "0")
		if op == "start" {
			r.Header.Set("X-Space-Path", enc(p))
			r.Header.Set("X-Space-Overwrite", "1")
			r.Header.Set("X-Space-Base", enc(strconv.Quote(base)))
		}
		w := httptest.NewRecorder()
		h.ServeHTTP(w, r)
		if w.Code != expect && !(op == "finish" && expect == 204 && w.Code == 202) {
			t.Fatalf("%s %d got %d want %d", op, id, w.Code, expect)
		}
		if expect < 300 && w.Header().Get("X-Space-Guard") != "1" {
			t.Fatal("missing guard")
		}
		return w.Header()
	}
	finish := func(id int) string {
		for i := 0; i < 200; i++ {
			res := call(id, "finish", "", "", 204)
			if res.Get("X-Space-Done") == "1" {
				raw, e := base64.RawURLEncoding.DecodeString(res.Get("X-Space-Conflict"))
				if e != nil {
					t.Fatal(e)
				}
				return string(raw)
			}
			time.Sleep(time.Millisecond * 15)
		}
		t.Fatal("publish timeout")
		return ""
	}
	for i, bytes := range []string{"one", "two"} {
		call(i+1, "start", "old", "", 200)
		call(i+1, "chunk", "", bytes, 200)
	}
	call(1, "start", "new", "", 409)
	h = restart()
	if finish(1) != "" {
		t.Fatal("initial write conflicted")
	}
	alternate := finish(2)
	if !strings.HasPrefix(alternate, "/Общая/photo (конфликт ") || !strings.HasSuffix(alternate, ").txt") || fs.files[p] != "one" || fs.files[alternate] != "two" {
		t.Fatal("lost edit", alternate, fs.files)
	}
	h = restart()
	saved := call(2, "start", "old", "", 200)
	if saved.Get("X-Space-Conflict") != enc(alternate) || saved.Get("X-Space-Done") != "1" || finish(2) != alternate {
		t.Fatal("lost resumable identity")
	}
	delete(fs.files, p)
	call(3, "start", "one", "", 200)
	call(3, "chunk", "", "new", 200)
	another := finish(3)
	if _, ok := fs.files[p]; ok || fs.files[another] != "new" || another == alternate {
		t.Fatal("deleted original overwritten", fs.files)
	}
}
