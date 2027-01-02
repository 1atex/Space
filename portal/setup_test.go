package main

import (
	"bytes"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"image"
	"image/png"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"strings"
	"testing"
	"time"
)

const sampleCode = "test-installation-code-948268322"

type setupMock struct {
	*memberMock
	writes  int
	failPut bool
}

func (m *setupMock) RoundTrip(req *http.Request) (*http.Response, error) {
	if req.Method != "PUT" {
		return m.memberMock.RoundTrip(req)
	}
	m.writes++
	var body map[string]any
	defer req.Body.Close()
	if req.URL.Path != "/api/v2/users/owner" || req.URL.Query().Get("disconnect") != "1" || req.Header.Get("Authorization") != "Bearer fake" ||
		json.NewDecoder(req.Body).Decode(&body) != nil || body["password"] != memberTestPassword || body["username"] != "owner" || body["additional_info"] != "keep this value" {
		return nil, errors.New("invalid setup request")
	}
	if m.failPut {
		return nil, errors.New("lost response")
	}
	return &http.Response{StatusCode: 200, Body: io.NopCloser(strings.NewReader("{}"))}, nil
}

func setupFixture(t *testing.T) *setupMock {
	t.Helper()
	m := &setupMock{memberMock: memberFixtureStart(t)}
	memberClient = &http.Client{Transport: m}
	cfg := &memberConfig{Owner: "owner", Spaces: []memberSpace{{ID: "common", Name: "Shared", GiB: 80}}}
	if err := cfg.plan(); err != nil {
		t.Fatal(err)
	}
	if err := cfg.save(); err != nil {
		t.Fatal(err)
	}
	body, e := memberBody("owner", memberExpected(cfg, "owner", cfg.users["owner"], nil), nil)
	if e != nil {
		t.Fatal(e)
	}
	body["id"] = 7
	body["additional_info"] = "keep this value"
	m.users = map[string]map[string]any{"owner": body}
	return m
}

func setupGrantFixture(t *testing.T, owner string, ttl int64) {
	t.Helper()
	digest := sha256.Sum256([]byte(sampleCode))
	if err := saveSetup(setupFile, setupGrant{owner, hex.EncodeToString(digest[:]), time.Now().Unix() + ttl}); err != nil {
		t.Fatal(err)
	}
}

func setupRequest() map[string]any {
	return map[string]any{"password": memberTestPassword, "cloud": "My cloud", "code": sampleCode}
}

func TestSetupLockedByDefault(t *testing.T) {
	m := setupFixture(t)
	d := setupRequest()
	reject := func(code string) {
		t.Helper()
		if _, e := setupOwner(code, d, false); e != denied {
			t.Fatal(e)
		}
	}
	reject(sampleCode)
	setupGrantFixture(t, "owner", -1)
	reject(sampleCode)
	setupGrantFixture(t, "other", 1800)
	reject(sampleCode)
	setupGrantFixture(t, "owner", 1800)
	reject(sampleCode + "x")
	d["password"] = "weak"
	if _, e := setupOwner(sampleCode, d, false); e != bad {
		t.Fatal(e)
	}
	d = setupRequest()
	d["logo"] = base64.StdEncoding.EncodeToString([]byte("<svg/>"))
	if _, e := setupOwner(sampleCode, d, false); e != bad {
		t.Fatal(e)
	}
	var buf bytes.Buffer
	_ = png.Encode(&buf, image.NewRGBA(image.Rect(0, 0, 65, 65)))
	d["logo"] = base64.StdEncoding.EncodeToString(buf.Bytes())
	if _, e := setupOwner(sampleCode, d, false); e != bad {
		t.Fatal(e)
	}
	if m.writes != 0 {
		t.Fatal("unexpected mutation")
	}
}

func TestSetupSingleUse(t *testing.T) {
	m := setupFixture(t)
	setupGrantFixture(t, "owner", 1800)
	d := setupRequest()
	var buf bytes.Buffer
	_ = png.Encode(&buf, image.NewRGBA(image.Rect(0, 0, 64, 64)))
	d["logo"] = base64.StdEncoding.EncodeToString(buf.Bytes())
	pre, e := setupOwner(sampleCode, d, true)
	if e != nil || pre["username"] != "owner" || pre["folderId"] != "common" || m.writes != 0 {
		t.Fatal(pre, e)
	}
	results := make(chan error, 2)
	for range 2 {
		go func() {
			_, e := setupOwner(sampleCode, d, false)
			results <- e
		}()
	}
	a, b := <-results, <-results
	if !((a == nil && b == denied) || (b == nil && a == denied)) || m.writes != 1 {
		t.Fatal(a, b, m.writes)
	}
	for _, f := range []string{setupFile, setupAttempt} {
		if _, err := os.Stat(f); !os.IsNotExist(err) {
			t.Fatal("unexpected pending setup", f)
		}
	}
	raw, err := os.ReadFile(setupDone)
	if err != nil || bytes.Contains(raw, []byte(memberTestPassword)) || bytes.Contains(raw, []byte(sampleCode)) {
		t.Fatal("unexpected completion record")
	}
	brand := readBrand()
	if brand.Cloud != "My cloud" || brand.Logo == "" {
		t.Fatal("brand not stored")
	}
	setupGrantFixture(t, "owner", 1800)
	if _, e = setupOwner(sampleCode, d, false); e != denied || m.writes != 1 {
		t.Fatal("completion marker did not prevent replay")
	}
}

func TestSetupLostReply(t *testing.T) {
	m := setupFixture(t)
	setupGrantFixture(t, "owner", 1800)
	m.failPut = true
	if _, e := setupOwner(sampleCode, setupRequest(), false); e == nil {
		t.Fatal("expected failure")
	}
	m.failPut = false
	d := setupRequest()
	d["password"] = "different-password"
	if _, e := setupOwner(sampleCode, d, false); e != denied || m.writes != 1 {
		t.Fatal("password changed twice")
	}
	if _, e := setupOwner(sampleCode, setupRequest(), false); e != nil || m.writes != 2 {
		t.Fatal(e)
	}
}

func TestSetupPostOnly(t *testing.T) {
	m := setupFixture(t)
	setupGrantFixture(t, "owner", 1800)
	for _, tc := range []struct {
		method, path, origin string
		header               bool
	}{
		{"GET", "setup", "", true},
		{"POST", "setup?code=x", "", true},
		{"POST", "setup-check", "https://other.invalid", true},
		{"POST", "setup", "", false},
	} {
		body, _ := json.Marshal(setupRequest())
		req := httptest.NewRequest(tc.method, apiPrefix+tc.path, bytes.NewReader(body))
		req.Header.Set("Content-Type", "application/json")
		req.Header.Set("Origin", tc.origin)
		if tc.header {
			req.Header.Set("X-Space", "1")
		}
		if err := handleAPI(httptest.NewRecorder(), req); err == nil {
			t.Fatal(tc)
		}
	}
	if m.writes != 0 {
		t.Fatal("unexpected mutation")
	}
}
