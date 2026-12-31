package main

import (
	"bytes"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"testing"
	"time"

	"github.com/pquerna/otp/totp"
)

func TestMFAWorkflow(t *testing.T) {
	fileServer(t, func(w http.ResponseWriter, r *http.Request) {
		if r.Method == "PROPFIND" && r.URL.Path == "/" {
			w.WriteHeader(207)
			return
		}
		if r.Method == "GET" && r.URL.Path == "/read" {
			w.WriteHeader(200)
			return
		}
		t.Error("unexpected DAV path", r.Method, r.URL.Path)
	})
	dir, h := updateFixture(t)
	before, prevSessions := mfa, sessions
	sessions = map[string]credentials{}
	file := filepath.Join(dir, "mfa.sqlite3")
	if e := initMFA(file); e != nil {
		t.Fatal(e)
	}
	defer func() { mfa.db.Close(); mfa = before; sessions = prevSessions }()
	c := credentials{u: "fixture", p: "test"}
	t.Setenv("SPACE_MFA_ENABLED", "0")
	login := func(code string, want error) string {
		t.Helper()
		w := httptest.NewRecorder()
		e := mfaSession(w, httptest.NewRequest("POST", "/_space/api/login", nil), c, map[string]any{"otp": code})
		if e != want {
			t.Fatalf("login got %v want %v", e, want)
		}
		cookies := w.Result().Cookies()
		if want != nil {
			if len(cookies) != 0 {
				t.Fatal("unexpected cookie")
			}
			return ""
		}
		if len(cookies) != 1 {
			t.Fatal("missing session cookie")
		}
		return cookies[0].Value
	}
	old, id := login("", nil), login("", nil)
	req := func(cookie, op, pw, code string, status int) map[string]any {
		t.Helper()
		body, _ := json.Marshal(map[string]string{"password": pw, "otp": code})
		r := httptest.NewRequest("POST", "/_space/api/mfa-"+op, bytes.NewReader(body))
		if op == "status" {
			r.Method = "GET"
		}
		r.Header.Set("Content-Type", "application/json")
		r.Header.Set("X-Space", "1")
		r.AddCookie(&http.Cookie{Name: cookieName, Value: cookie})
		w := releaseRequest(t, h, r, status)
		if w.Header().Get("Cache-Control") != "private, no-store" {
			t.Fatal("cache header missing")
		}
		for _, ck := range w.Result().Cookies() {
			if ck.Name == cookieName {
				id = ck.Value
			}
		}
		var out map[string]any
		if e := json.Unmarshal(w.Body.Bytes(), &out); e != nil {
			t.Fatal(e)
		}
		return out
	}
	req(id, "start", c.p, "", 403)
	t.Setenv("SPACE_MFA_ENABLED", "1")
	req(id, "start", "wrong", "", 400)
	pair := req(id, "start", c.p, "", 200)
	secret := pair["secret"].(string)
	if len(secret) != 32 || len(pair["qr"].(string)) < 100 {
		t.Fatal("missing pairing data")
	}
	now := time.Now()
	code, e := totp.GenerateCode(secret, now)
	if e != nil {
		t.Fatal(e)
	}
	req(old, "confirm", "", code, 409)
	req(id, "confirm", "", "invalid", 400)
	current := id
	enabled := req(id, "confirm", "", code, 200)
	if id == current || id == old {
		t.Fatal("session not rotated")
	}
	req(current, "status", "", "", 401)
	req(old, "status", "", "", 401)
	codes := enabled["codes"].([]any)
	if len(codes) != 8 {
		t.Fatal("wrong recovery count")
	}
	if e := mfa.db.Close(); e != nil {
		t.Fatal(e)
	}
	raw, e := os.ReadFile(file)
	if e != nil || bytes.Contains(raw, []byte(secret)) || bytes.Contains(raw, []byte(codes[0].(string))) {
		t.Fatal("plaintext factor material")
	}
	if e := initMFA(file); e != nil {
		t.Fatal(e)
	}
	t.Setenv("SPACE_MFA_ENABLED", "0")
	login("", mfaChallenge)
	login(code, mfaIncorrect)
	for _, test := range []struct{ method, path string }{
		{"GET", "/read"}, {"HEAD", "/read"}, {"PROPFIND", "/"}, {"PUT", "/write"},
		{"POST", "/_space/upload/v2/start"}, {"GET", "/_space/api/profile"}, {"GET", "/_space/api/events"}} {
		r := httptest.NewRequest(test.method, test.path, nil)
		r.SetBasicAuth(c.u, c.p)
		if w := releaseRequest(t, h, r, 403); w.Header().Get("X-Space-MFA") != "required" {
			t.Fatal("Windows must ask to pair")
		}
		if e := mfaGate(httptest.NewRecorder(), r, true); e != nil {
			t.Fatal("approved device blocked", e)
		}
	}
	req(id, "disable", c.p, "wrong", 400)
	recovery := codes[0].(string)
	id = login(recovery, nil)
	login(recovery, mfaIncorrect)
	if status := req(id, "status", "", "", 200); status["remaining"] != float64(7) || status["recovered"] != true {
		t.Fatal("recovery state")
	}
	req(id, "disable", "wrong", "", 400)
	renewed := req(id, "recovery", c.p, "", 200)["codes"].([]any)
	login(codes[1].(string), slow)
	delete(attempts, "mfa-user:"+c.u)
	login(codes[1].(string), mfaIncorrect)
	req(id, "disable", c.p, renewed[0].(string), 200)
	login("", nil)
	r := httptest.NewRequest("GET", "/read", nil)
	r.SetBasicAuth(c.u, c.p)
	releaseRequest(t, h, r, 200)
	if e := mfa.db.Close(); e != nil {
		t.Fatal(e)
	}
	if e = os.WriteFile(filepath.Join(dir, "mfa.key"), make([]byte, 32), 0600); e != nil {
		t.Fatal(e)
	}
	if e = initMFA(file); e == nil {
		t.Fatal("mismatched key accepted")
	}
}

func TestMFATimeWindow(t *testing.T) {
	const secret = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ" // RFC 6238 test seed
	now := time.Unix(1700000000, 0)
	for _, n := range []int64{-1, 0, 1} {
		code, e := totp.GenerateCode(secret, now.Add(time.Duration(n)*30*time.Second))
		if e != nil {
			t.Fatal(e)
		}
		step, e := mfaStep(secret, code, now, 0)
		if e != nil || step != now.Unix()/30+n {
			t.Fatal("clock skew", n)
		}
		if _, e = mfaStep(secret, code, now, step); e == nil {
			t.Fatal("step reused")
		}
	}
}
