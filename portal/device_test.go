package main

import (
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestPairing(t *testing.T) {
	d := &deviceStore{requests: map[string]deviceRequest{}, path: filepath.Join(t.TempDir(), "devices.db")}
	defer func() {
		if d.db != nil {
			d.db.Close()
		}
	}()
	user := credentials{u: "alice", p: "sample-password-for-pairing"}
	start := func() map[string]string {
		x, e := d.run("device-start", nil, credentials{})
		if e != nil {
			t.Fatal(e)
		}
		return x.(map[string]string)
	}
	q := start()
	data := map[string]any{"id": q["id"], "code": q["code"], "proof": "wrong"}
	if _, e := d.run("device-poll", data, user); e == nil {
		t.Fatal("invalid proof")
	}
	if _, e := d.run("device-approve", data, user); e != nil {
		t.Fatal(e)
	}
	if _, e := d.run("device-approve", data, user); e == nil {
		t.Fatal("replaced approval")
	}
	data["proof"] = q["proof"]
	x, e := d.run("device-poll", data, user)
	if e != nil {
		t.Fatal(e)
	}
	secret := x.(map[string]string)["credential"]
	if _, e := d.run("device-poll", data, user); e == nil {
		t.Fatal("redeemed twice")
	}
	d.db.Close()
	d.db = nil
	raw, e := os.ReadFile(d.path)
	if e != nil || strings.Contains(string(raw), user.p) || strings.Contains(string(raw), secret) {
		t.Fatal("stored reusable credential", e)
	}
	check := func(name, key string, want bool) {
		r := httptest.NewRequest("GET", "/", nil)
		r.SetBasicAuth(name, key)
		ok, err := d.resolve(r)
		_, pw, _ := r.BasicAuth()
		if ok != want || (err == nil) != want || want && pw != user.p {
			t.Fatal("unexpected resolution", ok, err)
		}
	}
	check("bob", secret, false)
	check("alice", devicePrefix+q["id"]+"."+token(), false)
	if _, e = d.run("device-revoke", data, credentials{u: "bob"}); e != nil {
		t.Fatal(e)
	}
	check("alice", secret, true)
	if _, e = d.run("device-revoke", data, user); e != nil {
		t.Fatal(e)
	}
	check("alice", secret, false)
	q = start()
	data = map[string]any{"id": q["id"], "code": "x"}
	for i := 0; i < 5; i++ {
		if _, e = d.run("device-approve", data, user); e == nil {
			t.Fatal("invalid code")
		}
	}
	data["code"] = q["code"]
	if _, e = d.run("device-approve", data, user); e == nil {
		t.Fatal("attempt limit")
	}
	start()
	d.expire(time.Now().Add(6 * time.Minute))
	if len(d.requests) != 0 {
		t.Fatal("expired requests")
	}
}
