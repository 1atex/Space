package main

import (
	"bytes"
	"crypto"
	"crypto/rand"
	"crypto/rsa"
	"crypto/sha256"
	"database/sql"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

// All fixtures live in test directories. Neither private signing material nor
// portal member credentials are read from the deployment.
func updateFixture(t *testing.T) (string, http.Handler) {
	t.Helper()
	dir := t.TempDir()
	t.Setenv("SPACE_INSTALLER", filepath.Join(dir, "Space.exe"))
	t.Setenv("SPACE_SPOOL", filepath.Join(dir, "spool"))
	beforeDomain, oldAttempts, oldHistory := domain, attempts, installations
	domain = "fixture.test"
	attempts = map[string]counter{}
	registry := &clientRegistry{path: filepath.Join(dir, "clients.sqlite3")}
	installations = registry
	t.Cleanup(func() {
		domain, attempts, installations = beforeDomain, oldAttempts, oldHistory
		if registry.db != nil {
			registry.db.Close()
		}
	})
	return dir, handler()
}

func releaseRequest(t *testing.T, h http.Handler, req *http.Request, status int) *httptest.ResponseRecorder {
	t.Helper()
	req.Host = domain
	w := httptest.NewRecorder()
	h.ServeHTTP(w, req)
	if w.Code != status {
		t.Fatalf("%s %s got %d want %d", req.Method, req.URL, w.Code, status)
	}
	return w
}

func putTestManifest(t *testing.T, dir, version string, b []byte, signer *rsa.PrivateKey) updateManifest {
	t.Helper()
	hash := sha256.Sum256(b)
	m := updateManifest{Version: version, Size: int64(len(b)), SHA256: hex.EncodeToString(hash[:])}
	toSign := fmt.Sprintf("SpaceDrive/update/v1\n%s\n%d\n%s\n", m.Version, m.Size, m.SHA256)
	d := sha256.Sum256([]byte(toSign))
	signature, err := rsa.SignPKCS1v15(rand.Reader, signer, crypto.SHA256, d[:])
	if err != nil {
		t.Fatal(err)
	}
	m.Signature = base64.StdEncoding.EncodeToString(signature)
	serialized, _ := json.Marshal(m)
	if err = os.WriteFile(filepath.Join(dir, "update.json"), serialized, 0600); err != nil {
		t.Fatal(err)
	}
	return m
}

func TestUpdatesSignedSnapshotAndLegacyURL(t *testing.T) {
	dir, h := updateFixture(t)
	get := func(route string, status int) *httptest.ResponseRecorder {
		return releaseRequest(t, h, httptest.NewRequest("GET", route, nil), status)
	}
	const manifestURL = "/_space/api/update"
	const installerURL = "/space/Space.exe"
	p := filepath.Join(dir, "Space.exe")
	b := []byte("MZ fake installer")
	if err := os.WriteFile(p, b, 0600); err != nil {
		t.Fatal(err)
	}
	get(manifestURL, 404)
	if !bytes.Equal(get(installerURL, 200).Body.Bytes(), b) {
		t.Fatal("old download path unavailable")
	}
	signer, err := rsa.GenerateKey(rand.Reader, 2048)
	if err != nil {
		t.Fatal(err)
	}
	first := putTestManifest(t, dir, "0.5.0", b, signer)
	var got updateManifest
	if err = json.Unmarshal(get(manifestURL, 200).Body.Bytes(), &got); err != nil || got != first {
		t.Fatal("manifest not preserved")
	}
	pinned := installerURL + "?sha256=" + got.SHA256
	if !bytes.Equal(get(pinned, 200).Body.Bytes(), b) {
		t.Fatal("pinned download mismatch")
	}
	get(pinned+"&sha256="+got.SHA256, 404)
	get(installerURL+"?sha256=", 404)
	get(installerURL+"?sha256="+strings.Repeat("a", 64), 404)
	req := httptest.NewRequest("GET", pinned, nil)
	req.Header.Set("Range", "bytes=0-1")
	if releaseRequest(t, h, req, 206).Body.String() != "MZ" {
		t.Error("wrong range")
	}
	changed := []byte("MZ next installer")
	next := putTestManifest(t, dir, "0.5.1", changed, signer)
	get(manifestURL, 404) // valid JSON and same size but signature covers a different binary
	get(pinned, 404)
	if err = os.WriteFile(p, changed, 0600); err != nil {
		t.Fatal(err)
	}
	if err = json.Unmarshal(get(manifestURL, 200).Body.Bytes(), &got); err != nil || got != next {
		t.Fatal("did not reload release")
	}
	get(pinned, 404)
	if !bytes.Equal(get(installerURL+"?sha256="+next.SHA256, 200).Body.Bytes(), changed) {
		t.Fatal("new download mismatch")
	}
	if err = os.WriteFile(p, []byte("truncated"), 0600); err != nil {
		t.Fatal(err)
	}
	get(manifestURL, 404)
	if err = os.WriteFile(filepath.Join(dir, "update.json"), []byte("{}"), 0600); err != nil {
		t.Fatal(err)
	}
	get(manifestURL, 404)
}

func clientHeaders(version string, id int) http.Header {
	headers := make(http.Header)
	headers.Set("X-Space-Device", fmt.Sprintf("%032x", id))
	headers.Set("X-Space-Version", version)
	return headers
}

func TestUpdatesBasicAuthAndEventNotifications(t *testing.T) {
	_, h := updateFixture(t)
	fileServer(t, func(w http.ResponseWriter, r *http.Request) {
		if r.Method != "PROPFIND" || r.URL.Path != "/" {
			t.Error("unexpected DAV request")
		}
		if r.Header.Get("X-Space-Device") != "" || r.Header.Get("X-Space-Update-State") != "" {
			t.Error("forwarded installation metadata to WebDAV")
		}
		if r.Header.Get("X-Real-IP") == "192.0.2.2" {
			w.WriteHeader(401)
			return
		}
		w.WriteHeader(207)
	})
	request := func(headers http.Header, ip string, expected int) {
		req := httptest.NewRequest("GET", "/_space/api/events", nil)
		req.Header = headers.Clone()
		req.Header.Set("X-Real-IP", ip)
		req.SetBasicAuth("fixture", "test")
		response := releaseRequest(t, h, req, expected)
		if strings.Contains(response.Body.String(), "lastSeen") || strings.Contains(response.Body.String(), "version") || strings.Contains(response.Body.String(), "updateState") {
			t.Error("events leaked version data")
		}
	}
	old := revision
	withState := clientHeaders("0.12.0", 1)
	withState.Set("X-Space-Update-State", "failed")
	request(withState, "192.0.2.2", 401)
	request(http.Header{}, "192.0.2.1", 200)
	request(clientHeaders("not-a-version", 1), "192.0.2.1", 200)
	if old != revision || installations.db != nil {
		t.Fatal("tracked legacy, malformed, or unauthorized client")
	}
	request(withState, "192.0.2.1", 200)
	if got := installations.versions(time.Now())["fixture"]; len(got) != 1 || got[0].UpdateState != "failed" {
		t.Fatal("missing approved report", got)
	}
	old = revision
	request(clientHeaders("0.5.0", 1), "192.0.2.1", 200)
	if revision == old {
		t.Fatal("no notice for new installation")
	}
	old = revision
	request(clientHeaders("0.5.0", 1), "192.0.2.1", 200)
	if revision != old {
		t.Fatal("heartbeat caused an event loop")
	}
	request(clientHeaders("0.5.1", 1), "192.0.2.1", 200)
	if revision == old {
		t.Fatal("no notice for new version")
	}
	result := map[string]any{"members": []map[string]any{{"username": "fixture"}, {"username": "legacy"}}}
	addClientVersions(result)
	records := result["members"].([]map[string]any)
	if clients := records[0]["clients"].([]clientVersion); len(clients) != 1 || clients[0].Version != "0.5.1" || clients[0].LastSeen == 0 {
		t.Fatal("unexpected installation list")
	}
	if result["currentVersion"] != "" || records[1]["clients"].([]clientVersion) == nil {
		t.Error("legacy fallback")
	}
	for _, p := range []string{"192.0.2.", "00000000000000000000000000000001"} {
		if b, e := os.ReadFile(installations.path); e != nil || bytes.Contains(b, []byte(p)) {
			t.Error("unexpected database content")
		}
	}
	// HTTP Basic alone never grants access to the owner-only list.
	req := httptest.NewRequest("GET", "/_space/api/people", nil)
	req.SetBasicAuth("fixture", "test")
	releaseRequest(t, h, req, 401)
}

func TestUpdatesStateMigration(t *testing.T) {
	dir, _ := updateFixture(t)
	now := time.Now().Truncate(time.Millisecond)
	path := filepath.Join(dir, "previous.sqlite3")
	db, e := sql.Open("sqlite", path)
	if e != nil {
		t.Fatal(e)
	}
	_, e = db.Exec("CREATE TABLE clients (username TEXT NOT NULL, device BLOB NOT NULL, version TEXT NOT NULL, last_seen INTEGER NOT NULL, PRIMARY KEY(username,device)) WITHOUT ROWID")
	if e != nil {
		t.Fatal(e)
	}
	_, e = db.Exec("INSERT INTO clients VALUES ('alice', zeroblob(32), '0.11.0', ?)", now.UnixMilli())
	if e != nil {
		t.Fatal(e)
	}
	if e = db.Close(); e != nil {
		t.Fatal(e)
	}
	s := &clientRegistry{path: path}
	defer func() {
		if s.db != nil {
			s.db.Close()
		}
	}()
	if got := s.versions(now)["alice"]; len(got) != 1 || got[0].Version != "0.11.0" || got[0].UpdateState != "" {
		t.Fatal("previous version lost", got)
	}
	h := clientHeaders("0.12.0", 3)
	h.Set("X-Space-Update-State", "downloading")
	if !s.observe("bob", h, now) {
		t.Fatal("first report")
	}
	for i, value := range []string{"files", "transfer", "ready", "deferred", "trial", "manual", "failed", "idle", "checking"} {
		h.Set("X-Space-Update-State", value)
		at := now.Add(time.Duration(i+1) * time.Second)
		if s.observe("bob", h, at) {
			t.Fatal("status caused global wakeup")
		}
		if got := s.versions(at)["bob"]; len(got) != 1 || got[0].UpdateState != value {
			t.Fatal("missing state", got)
		}
	}
	if e = s.db.Close(); e != nil {
		t.Fatal(e)
	}
	s.db = nil
	if got := s.versions(now.Add(time.Minute))["bob"][0].UpdateState; got != "checking" {
		t.Fatal("state lost on restart", got)
	}
	if got := s.versions(now.Add(11 * time.Minute))["bob"][0].UpdateState; got != "" {
		t.Fatal("stale state", got)
	}
	h.Add("X-Space-Update-State", "failed")
	if updateState(h) != "" {
		t.Fatal("ambiguous state")
	}
	h.Set("X-Space-Update-State", "private-file-name")
	s.observe("bob", h, now.Add(12*time.Minute))
	if got := s.versions(now.Add(12 * time.Minute))["bob"][0].UpdateState; got != "" {
		t.Fatal("stored arbitrary text")
	}
}

func TestUpdatesClientRetentionAndRestart(t *testing.T) {
	dir, _ := updateFixture(t)
	s := installations
	now := time.Now().Truncate(time.Millisecond)
	report := clientHeaders("0.5.0", 1)
	if !s.observe("test", report, now) {
		t.Fatal("first report")
	}
	if s.observe("test", report, now.Add(time.Minute)) {
		t.Fatal("reported duplicate update")
	}
	if got := s.versions(now.Add(time.Minute))["test"][0].LastSeen; got != now.UnixMilli() {
		t.Error("heartbeat wrote too soon")
	}
	if s.observe("test", report, now.Add(6*time.Minute)) {
		t.Fatal("heartbeat notified users")
	}
	if err := s.db.Close(); err != nil {
		t.Fatal(err)
	}
	s.db = nil
	reopened := &clientRegistry{path: filepath.Join(dir, "clients.sqlite3")}
	defer func() {
		if reopened.db != nil {
			reopened.db.Close()
		}
	}()
	rows := reopened.versions(now.Add(7 * time.Minute))["test"]
	if len(rows) != 1 || rows[0].LastSeen != now.Add(6*time.Minute).UnixMilli() {
		t.Fatal("registry did not survive restart")
	}
	if len(reopened.versions(now.Add(31*24*time.Hour))) != 0 {
		t.Fatal("expired clients retained")
	}
	for i := 1; i <= maxPerMember+8; i++ {
		reopened.observe("other", clientHeaders("0.5.0", i), now.Add(time.Duration(i)*time.Second))
	}
	if len(reopened.versions(now.Add(time.Minute))["other"]) != maxPerMember {
		t.Fatal("account cap not enforced")
	}
}

func TestUpdatesDAVWriteRouting(t *testing.T) {
	historyFixture(t)
	fileServer(t, func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/" && r.Method == "PROPFIND" {
			w.WriteHeader(207)
			return
		}
		if r.URL.Path == "/Пример/Space.exe" && r.Method == "PROPFIND" && r.Header.Get("Depth") == "0" {
			w.WriteHeader(404)
			return
		}
		if r.URL.Path != "/Пример/Space.exe" || r.Method != "PUT" {
			t.Error("DAV request changed")
		}
		io.Copy(io.Discard, r.Body)
		w.WriteHeader(201)
	})
	_, h := updateFixture(t)
	req := httptest.NewRequest("PUT", "/Пример/Space.exe", strings.NewReader("test"))
	req.SetBasicAuth("fixture", "test")
	releaseRequest(t, h, req, 201)
}
