package main

import (
	"bytes"
	"crypto/sha256"
	"net/http"
	"net/http/httptest"
	"path/filepath"
	"testing"
	"time"
)

func TestBrowserPersistence(t *testing.T) {
	before, previous := mfa, sessions
	sessions = map[string]credentials{}
	file := filepath.Join(t.TempDir(), "mfa.sqlite3")
	if e := initMFA(file); e != nil {
		t.Fatal(e)
	}
	defer func() { mfa.db.Close(); mfa = before; sessions = previous }()
	user := credentials{u: "noon", p: "fixture-Only-test"}
	login := func(remember bool) *http.Request {
		w := httptest.NewRecorder()
		r := httptest.NewRequest("POST", "https://example.test/", nil)
		if e := session(w, r, user, remember); e != nil {
			t.Fatal(e)
		}
		ck := w.Result().Cookies()[0]
		if !ck.Secure || !ck.HttpOnly || ck.SameSite != http.SameSiteLaxMode || remember && ck.MaxAge != 30*86400 || !remember && ck.MaxAge != 43200 {
			t.Fatal("cookie properties")
		}
		r.AddCookie(ck)
		return r
	}
	check := func(r *http.Request, expected bool) {
		t.Helper()
		delete(sessions, sid(r))
		if e := resumeBrowser(r); e != nil {
			t.Fatal(e)
		}
		c, ok := sessions[sid(r)]
		if ok != expected || ok && (c.u != user.u || c.p != user.p || c.until.Before(time.Now())) {
			t.Fatal("wrong session after restart")
		}
	}
	a, b, tmp := login(true), login(true), login(false)
	var cipher []byte
	if e := mfa.db.QueryRow("SELECT sealed FROM browser_sessions LIMIT 1").Scan(&cipher); e != nil || bytes.Contains(cipher, []byte(user.p)) {
		t.Fatal("unsafe credential storage")
	}
	if e := mfa.db.Close(); e != nil {
		t.Fatal(e)
	}
	if e := initMFA(file); e != nil {
		t.Fatal(e)
	}
	check(a, true)
	check(b, true)
	check(tmp, false)
	if e := session(httptest.NewRecorder(), a, credentials{}, false); e != nil {
		t.Fatal(e)
	}
	check(a, false)
	check(b, true)
	c := login(true)
	key := sha256.Sum256([]byte(sid(c)))
	if _, e := mfa.db.Exec("UPDATE browser_sessions SET expires=0 WHERE digest=?", key[:]); e != nil {
		t.Fatal(e)
	}
	check(c, false)
	if e := forgetBrowsers(user.u); e != nil {
		t.Fatal(e)
	}
	check(b, false)
	if canonicalLogin("NooN") != "noon" || canonicalLogin("Kent") != "" || canonicalLogin("../noon") != "" {
		t.Fatal("invalid username normalization")
	}
	if setDisplayName("noon", "Noon") != nil || setDisplayName("noon", "someone") == nil || displayName("noon") != "Noon" {
		t.Fatal("casing escaped account boundary")
	}
	mfa.protected["noon"] = true
	w := httptest.NewRecorder()
	if e := mfaSession(w, a, user, map[string]any{"remember": "yes"}); e != mfaChallenge || len(w.Result().Cookies()) != 0 {
		t.Fatal("persistence must require MFA")
	}
}
