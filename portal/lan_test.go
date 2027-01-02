package main

import (
	"crypto/sha256"
	"encoding/base64"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

func TestLANLocate(t *testing.T) {
	f := setupQuick(t)
	prev := lan
	lan = newLAN()
	defer func() { lan = prev }()
	lookup := func(user string, ids []string, status int) []any {
		t.Helper()
		body, _ := json.Marshal(map[string]any{"pairs": ids})
		req := httptest.NewRequest("POST", "https://"+domain+"/_space/api/lan-locate", strings.NewReader(string(body)))
		req.Header.Set("X-Space", "1")
		req.Header.Set("Content-Type", "application/json")
		if user != "" {
			req.SetBasicAuth(user, "test")
		}
		w := httptest.NewRecorder()
		f.ServeHTTP(w, req)
		if w.Code != status {
			t.Fatalf("locate got %d expected %d", w.Code, status)
		}
		if status != 200 {
			return nil
		}
		var data map[string]any
		if json.Unmarshal(w.Body.Bytes(), &data) != nil || w.Header().Get("Cache-Control") != "no-store" {
			t.Fatal("invalid lookup reply")
		}
		return data["peers"].([]any)
	}
	ids := []string{token(), token(), token(), token()}
	for i, id := range ids {
		pair := lanPair{host: "writer", guest: "reader", addr: fmt.Sprintf("10.0.0.%d:2000", i+1), fingerprint: token(), until: time.Now().Add(time.Hour)}
		if i == 2 {
			pair.guest = "writer"
		}
		if i == 3 {
			pair.until = time.Now().Add(-time.Hour)
		}
		lan.pairs[id] = pair
	}
	lookup("", ids, 401)
	lookup("reader", []string{ids[0], ids[0]}, 400)
	lookup("reader", append(ids, "invalid"), 400)
	lookup("reader", make([]string, 9), 400)
	if len(lookup("writer", ids[:2], 200)) != 0 {
		t.Fatal("leaked guest addresses")
	}
	before := lan.pairs[ids[0]]
	peers := lookup("reader", ids, 200)
	if len(peers) != 2 || lan.pairs[ids[0]] != before {
		t.Fatal("unexpected peer count or lease change")
	}
	for i, v := range peers {
		item := v.(map[string]any)
		if item["address"] != lan.pairs[ids[i]].addr || item["fingerprint"] != lan.pairs[ids[i]].fingerprint || item["pair"] != ids[i] {
			t.Fatal("mismatched address")
		}
	}
}

func TestLANAccessAndVersion(t *testing.T) {
	f := setupQuick(t)
	prev := lan
	lan = newLAN()
	defer func() { lan = prev }()
	post := func(user, op string, data map[string]string, want int) map[string]any {
		t.Helper()
		b, _ := json.Marshal(data)
		req := httptest.NewRequest("POST", "https://"+domain+"/_space/api/lan-"+op, strings.NewReader(string(b)))
		req.Header.Set("X-Space", "1")
		req.Header.Set("Content-Type", "application/json")
		if user != "" {
			req.SetBasicAuth(user, "test")
		}
		w := httptest.NewRecorder()
		f.ServeHTTP(w, req)
		if w.Code != want {
			t.Fatalf("%s %s got %d expected %d", user, op, w.Code, want)
		}
		var m map[string]any
		if want == 200 && (json.Unmarshal(w.Body.Bytes(), &m) != nil || w.Header().Get("Cache-Control") != "no-store") {
			t.Fatal("invalid reply")
		}
		return m
	}
	fp := strings.Repeat("a", 64)
	opening := map[string]string{"address": "192.168.10.32:18720", "fingerprint": fp}
	post("", "open", opening, 401)
	code := post("writer", "open", opening, 200)["code"].(string)
	if !lanCode.MatchString(code) {
		t.Fatal("code format")
	}
	j := map[string]string{"code": code}
	pair := post("reader", "join", j, 200)
	post("reader", "join", j, 403)
	if pair["address"] != opening["address"] || pair["fingerprint"] != fp {
		t.Fatal("pair mismatch")
	}
	p := map[string]string{"pair": pair["pair"].(string), "path": quickPath}
	blocks := map[string]string{"pair": p["pair"], "path": quickPath, "offset": "0", "block": "2", "count": "2", "etag": fmt.Sprintf("\"%x\"", "old")}
	post("", "blocks", blocks, 401)
	post("writer", "blocks", blocks, 403)
	post("outsider", "blocks", blocks, 403)
	for k, v := range map[string]string{"block": "2097153", "count": "9", "offset": "-1"} {
		old := blocks[k]
		blocks[k] = v
		post("reader", "blocks", blocks, 400)
		blocks[k] = old
	}
	digests := post("reader", "blocks", blocks, 200)
	if digests["offset"] != float64(0) || digests["size"] != float64(3) || digests["etag"] != blocks["etag"] {
		t.Fatal("bad block identity")
	}
	for i, part := range []string{"ol", "d"} {
		h := sha256.Sum256([]byte(part))
		if digests["hashes"].([]any)[i] != base64.StdEncoding.EncodeToString(h[:]) {
			t.Fatal("incorrect block digest")
		}
	}
	post("reader", "blocks", blocks, 200)
	if len(lan.digests) != 1 {
		t.Fatal("digest cache")
	}
	post("outsider", "ticket", p, 403)
	post("writer", "ticket", p, 403)
	for _, path := range []string{"/Общая/../private", "/Общая", "/Общая/.space-1.part", "/other/file"} {
		post("reader", "ticket", map[string]string{"pair": p["pair"], "path": path}, 403)
	}
	get := func() map[string]string {
		result := post("reader", "ticket", p, 200)
		if result["size"] != float64(3) || result["etag"] != fmt.Sprintf("\"%x\"", "old") {
			t.Fatal("missing version")
		}
		return map[string]string{"ticket": result["ticket"].(string), "fingerprint": fp}
	}
	k := get()
	post("reader", "redeem", k, 403)
	post("writer", "redeem", map[string]string{"ticket": k["ticket"], "fingerprint": strings.Repeat("b", 64)}, 403)
	if post("writer", "redeem", k, 200)["path"] != quickPath {
		t.Fatal("wrong file")
	}
	post("writer", "redeem", k, 403)
	expired := get()
	lan.expire(time.Now().Add(time.Minute))
	post("writer", "redeem", expired, 403)
	race := get()
	var wins atomic.Int32
	var wg sync.WaitGroup
	for i := 0; i < 16; i++ {
		wg.Go(func() {
			req := httptest.NewRequest("POST", "https://"+domain+"/", nil)
			if _, e := lan.redeem(req, credentials{u: "writer", p: "test"}, race["ticket"], fp); e == nil {
				wins.Add(1)
			}
		})
	}
	wg.Wait()
	if wins.Load() != 1 {
		t.Fatal("ticket replay", wins.Load())
	}
	k = get()
	f.files.mu.Lock()
	f.files.files[quickPath] = "new"
	f.files.mu.Unlock()
	post("reader", "blocks", blocks, 403)
	blocks["etag"] = fmt.Sprintf("\"%x\"", "new")
	post("reader", "blocks", blocks, 200)
	post("writer", "redeem", k, 403)
	k = map[string]string{"ticket": post("reader", "ticket", p, 200)["ticket"].(string), "fingerprint": fp}
	policies["reader"] = policies["outsider"]
	post("reader", "blocks", blocks, 403)
	post("writer", "redeem", k, 403)
	post("reader", "ticket", p, 403)
	lan.expire(time.Now().Add(9 * time.Hour))
	if len(lan.grants)+len(lan.pairs)+len(lan.codes)+len(lan.digests) != 0 {
		t.Fatal("stale grants")
	}
}

func TestLANBlockRanges(t *testing.T) {
	var gets atomic.Int32
	original := davOrigin
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		gets.Add(1)
		if r.Header.Get("If-Match") != "\"v1\"" || r.Header.Get("Range") != "bytes=4294967297-4294967300" {
			w.WriteHeader(412)
			return
		}
		w.Header().Set("ETag", "\"v1\"")
		w.Header().Set("Content-Length", "4")
		w.Header().Set("Content-Range", "bytes 4294967297-4294967300/4294967301")
		switch r.URL.Path {
		case "/bad":
			w.Header().Set("Content-Range", "bytes 0-3/4294967301")
		case "/stale":
			w.Header().Set("ETag", "\"v2\"")
		case "/ignored":
			w.WriteHeader(200)
			return
		}
		w.WriteHeader(206)
		w.Write([]byte("abcd"))
	}))
	defer srv.Close()
	davOrigin = srv.URL
	defer func() { davOrigin = original }()
	l := newLAN()
	c := credentials{u: "reader", p: "test"}
	r := httptest.NewRequest("POST", "https://example.test/", nil)
	k := lanRange{"reader", "/ok", "\"v1\"", 4294967301, 4294967297, 2, 2}
	for i := 0; i < 2; i++ {
		hashes, e := l.hashes(r, c, k)
		if e != nil || len(hashes) != 2 {
			t.Fatal("range digest", e)
		}
	}
	if gets.Load() != 1 {
		t.Fatal("duplicate storage read")
	}
	for _, p := range []string{"/bad", "/stale", "/ignored"} {
		k.path = p
		if _, e := l.hashes(r, c, k); e == nil {
			t.Fatal("invalid range accepted", p)
		}
	}
}

func TestLANPrivateOnly(t *testing.T) {
	l := newLAN()
	for _, ip := range []string{"127.0.0.1:8080", "8.8.8.8:8080", "192.168.0.1:22", "169.254.1.1:8000", "[::1]:8000", "example.org:8080", "[::ffff:10.1.1.2]:9000"} {
		if _, e := l.open(credentials{u: "host"}, ip, strings.Repeat("e", 64)); e == nil {
			t.Fatal("unsafe endpoint", ip)
		}
	}
	if _, e := l.open(credentials{u: "host"}, "10.0.0.1:1234", ""); e == nil {
		t.Fatal("missing fingerprint")
	}
}
