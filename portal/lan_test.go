package main

import (
	"encoding/json"
	"fmt"
	"net/http/httptest"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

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
	post("writer", "redeem", k, 403)
	k = map[string]string{"ticket": post("reader", "ticket", p, 200)["ticket"].(string), "fingerprint": fp}
	policies["reader"] = policies["outsider"]
	post("writer", "redeem", k, 403)
	post("reader", "ticket", p, 403)
	lan.expire(time.Now().Add(9 * time.Hour))
	if len(lan.grants)+len(lan.pairs)+len(lan.codes) != 0 {
		t.Fatal("stale grants")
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
