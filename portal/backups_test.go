package main

import (
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

const backupTestConfig = `{"owner":"fixture","spaces":[{"id":"fixture-id","name":"Общая","gib":1,"members":["friend"]}]}`

func backupSetup(t *testing.T) (*journal, *historyDAVFS, string, credentials) {
	t.Helper()
	t.Chdir(t.TempDir())
	dir := t.TempDir()
	t.Setenv("SPACE_BACKUP_DIR", dir)
	if e := os.WriteFile("access.json", []byte(backupTestConfig), 0600); e != nil {
		t.Fatal(e)
	}
	history, fs := historySetup(t)
	policies["fixture"] = accountInfo{Owner: true, Folders: []folderInfo{{Name: "Общая", Role: "write", QuotaBytes: 1024}}, expiry: time.Now().Add(time.Hour)}
	c := credentials{u: "fixture", p: "test", until: time.Now().Add(time.Hour)}
	oldSessions, oldAttempts, oldJobs := sessions, attempts, backupJobs.byID
	sessions = map[string]credentials{"first": c, "other": c, "friend": {u: "friend", p: "test", until: c.until}}
	attempts = map[string]counter{}
	backupJobs.byID = map[string]*backupJob{}
	t.Cleanup(func() { sessions, attempts, backupJobs.byID = oldSessions, oldAttempts, oldJobs })
	status := backupStatus{Online: true, CheckedAt: time.Now().UnixMilli(), Snapshots: []backupSnapshot{{ID: strings.Repeat("a", 64), At: time.Now().UnixMilli()}}}
	if e := backupWrite(filepath.Join(dir, "status.json"), status); e != nil {
		t.Fatal(e)
	}
	return history, fs, dir, c
}

func backupCall(t *testing.T, session, query, data string, want int) map[string]any {
	t.Helper()
	verb := "GET"
	if data != "" {
		verb = "POST"
	}
	r := httptest.NewRequest(verb, apiPrefix+"backups"+query, strings.NewReader(data))
	if session == "basic" {
		r.SetBasicAuth("fixture", "test")
	} else if session != "" {
		r.AddCookie(&http.Cookie{Name: cookieName, Value: session})
	}
	r.Header.Set("X-Space", "1")
	r.Header.Set("X-Space-Language", "en")
	r.Header.Set("Content-Type", "application/json")
	w := httptest.NewRecorder()
	if e := handleAPI(w, r); e != nil {
		fail(w, r, e)
	}
	if w.Code != want {
		t.Fatalf("%s %s: %d want %d %s", verb, query, w.Code, want, w.Body)
	}
	var d map[string]any
	if err := json.Unmarshal(w.Body.Bytes(), &d); err != nil {
		t.Fatal(err)
	}
	return d
}

func TestBackupsOwnerAndQueue(t *testing.T) {
	_, _, dir, _ := backupSetup(t)
	backupCall(t, "", "", "", 401)
	backupCall(t, "basic", "", "", 401)
	backupCall(t, "friend", "", "", 403)
	status := backupCall(t, "first", "", "", 200)
	if status["enabled"] != true || status["online"] != true || len(status["snapshots"].([]any)) != 1 {
		t.Fatal(status)
	}
	snapshot := strings.Repeat("a", 64)
	list := fmt.Sprintf(`{"action":"list","snapshot":"%s","path":"/"}`, snapshot)
	backupCall(t, "first", "", strings.Replace(list, snapshot, "../invalid", 1), 400)
	backupCall(t, "first", "", strings.Replace(list, `"/"`, `"/../x"`, 1), 400)
	backupCall(t, "first", "", strings.Replace(list, `"/"`, `"/Other"`, 1), 403)
	backupCall(t, "first", "", strings.Replace(list, "list", "restore", 1), 400)
	backupCall(t, "first", "", strings.Replace(list, snapshot, strings.Repeat("b", 64), 1), 404)
	backupCall(t, "first", "?job=../../access.json", "", 404)
	job := field(backupCall(t, "first", "", list, 200), "job")
	q := "?job=" + job
	p := filepath.Join(dir, job)
	b, e := os.ReadFile(p + ".req")
	if e != nil || len(job) != 32 || strings.Contains(string(b), "first") || strings.Contains(string(b), "fixture") {
		t.Fatal(e, string(b))
	}
	if d := backupCall(t, "first", q, "", 200); d["state"] != "queued" {
		t.Fatal(d)
	}
	backupCall(t, "other", q, "", 404)
	if e = os.Rename(p+".req", p+".run"); e != nil {
		t.Fatal(e)
	}
	if d := backupCall(t, "first", q, "", 200); d["state"] != "running" {
		t.Fatal(d)
	}
	result := backupResult{State: "done", Items: []backupItem{{Path: "/Общая", Dir: true}, {Path: "/Private", Dir: true}}}
	if e = backupWrite(p+".json", result); e != nil {
		t.Fatal(e)
	}
	if d := backupCall(t, "first", q, "", 200); len(d["items"].([]any)) != 1 {
		t.Fatal(d)
	}
	if e = backupWrite(p+".json", backupResult{State: "error", Error: "internal-secret"}); e != nil {
		t.Fatal(e)
	}
	if d := backupCall(t, "first", q, "", 200); d["error"] != "The backup operation failed." {
		t.Fatal(d)
	}
	backupCall(t, "first", "", `{"action":"save","path":"/"}`, 400)
	backupCall(t, "first", "", `{"action":"save"}`, 200)
	backupCall(t, "first", "", `{"action":"save"}`, 429)
	t.Setenv("SPACE_BACKUP_DIR", "")
	if d := backupCall(t, "first", "", "", 200); d["enabled"] != false {
		t.Fatal(d)
	}
}

func TestBackupsPublishOnce(t *testing.T) {
	h, fs, dir, _ := backupSetup(t)
	const p = "/Общая/deleted/example.bin"
	fs.files[p] = "current"
	body := fmt.Sprintf(`{"action":"restore","snapshot":"%s","path":"%s"}`, strings.Repeat("a", 64), p)
	job := field(backupCall(t, "first", "", body, 200), "job")
	file := filepath.Join(dir, job)
	b := []byte("historical")
	if e := os.WriteFile(file+".data", b, 0600); e != nil {
		t.Fatal(e)
	}
	reply := backupResponse{backupResult: backupResult{State: "ready", Path: p}, RootID: "fixture-id", SHA256: fmt.Sprintf("%x", sha256.Sum256(b)), Size: int64(len(b))}
	if e := backupWrite(file+".json", reply); e != nil {
		t.Fatal(e)
	}
	deadline := time.Now().Add(8 * time.Second)
	for {
		d := backupCall(t, "first", "?job="+job, "", 200)
		if d["state"] == "done" {
			break
		}
		if time.Now().After(deadline) || d["state"] == "error" {
			t.Fatal(d)
		}
		time.Sleep(100 * time.Millisecond)
	}
	target := "/Общая/example (restored " + job[:8] + ").bin"
	if d := backupCall(t, "first", "?job="+job, "", 200); d["path"] != target {
		t.Fatal(d)
	}
	if _, e := os.Stat(file + ".data"); !os.IsNotExist(e) {
		t.Fatal(e)
	}
	fs.mu.Lock()
	defer fs.mu.Unlock()
	if fs.files[p] != "current" || fs.files[target] != "historical" || len(fs.files) != 4 {
		t.Fatal(fs.files)
	}
	var count int
	if e := h.db.QueryRow("SELECT COUNT(*) FROM events WHERE path=? AND action='create' AND pending=0", target).Scan(&count); e != nil || count != 1 {
		t.Fatal(count, e)
	}
}

func TestBackupsFailClosed(t *testing.T) {
	_, fs, dir, c := backupSetup(t)
	r := httptest.NewRequest("GET", "/", nil)
	j := backupJob{backupRequest: backupRequest{Job: token()[:32], Action: "restore", Path: "/Общая/file"}, root: "fixture-id", dir: dir, session: "first"}
	file := []byte("stored")
	if e := os.WriteFile(j.file(".data"), file, 0600); e != nil {
		t.Fatal(e)
	}
	resp := backupResponse{backupResult: backupResult{Path: j.Path}, RootID: "wrong", SHA256: strings.Repeat("0", 64), Size: int64(len(file))}
	if e := j.restore(r, c, resp); e == nil {
		t.Fatal("wrong root")
	}
	resp.RootID = j.root
	if e := j.restore(r, c, resp); e == nil {
		t.Fatal("wrong digest")
	}
	resp.SHA256 = fmt.Sprintf("%x", sha256.Sum256(file))
	fs.files[j.destination()] = "existing"
	if e := j.restore(r, c, resp); e == nil {
		t.Fatal("existing destination")
	}
	policies["fixture"].Folders[0].QuotaBytes = 1
	if e := j.restore(r, c, resp); e != upstreamError(507) {
		t.Fatal("quota", e)
	}
	delete(sessions, "first")
	if e := j.restore(r, c, resp); e != denied {
		t.Fatal("logged out", e)
	}
	if len(fs.files) != 3 || fs.files[j.destination()] != "existing" {
		t.Fatal(fs.files)
	}
}
