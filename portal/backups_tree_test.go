package main

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

func treeFixture(t *testing.T, dir, job, p string, restore bool, items []treeEntry, blob string) backupResponse {
	t.Helper()
	var b bytes.Buffer
	h := backupResponse{backupResult: backupResult{State: "ready", Path: p}, RootID: "fixture-id"}
	for _, v := range items {
		if v.Dir {
			h.Dirs++
		} else {
			h.Files++
			h.Size += v.Size
			if restore && v.SHA256 == "" {
				v.SHA256 = fmt.Sprintf("%x", sha256.Sum256([]byte(blob[v.Offset:v.Offset+v.Size])))
			}
		}
		if e := json.NewEncoder(&b).Encode(v); e != nil {
			t.Fatal(e)
		}
	}
	h.ManifestSHA256 = fmt.Sprintf("%x", sha256.Sum256(b.Bytes()))
	base := filepath.Join(dir, job)
	if e := os.WriteFile(base+".manifest", b.Bytes(), 0600); e != nil {
		t.Fatal(e)
	}
	if restore {
		h.SHA256 = fmt.Sprintf("%x", sha256.Sum256([]byte(blob)))
		if e := os.WriteFile(base+".data", []byte(blob), 0600); e != nil {
			t.Fatal(e)
		}
	}
	if e := backupWrite(base+".json", h); e != nil {
		t.Fatal(e)
	}
	return h
}

func treeWait(t *testing.T, id, state string) map[string]any {
	t.Helper()
	end := time.Now().Add(14 * time.Second)
	for {
		out := backupCall(t, "first", "?job="+id, "", 200)
		if field(out, "state") == state {
			return out
		}
		if time.Now().After(end) || field(out, "state") == "error" {
			t.Fatal(out)
		}
		time.Sleep(170 * time.Millisecond)
	}
}

func TestTimeMachineOwnerFlow(t *testing.T) {
	_, fs, dir, _ := backupSetup(t)
	p := "/Общая/Монтаж"
	fs.files[p] = collection
	fs.files[p+"/current"] = "latest"
	fs.files[p+"/edit"] = "v2"
	req := fmt.Sprintf(`{"action":"tree","snapshot":"%s","path":"%s"}`, strings.Repeat("a", 64), p)
	backupCall(t, "first", "", req, 409)
	status := currentBackupStatus(dir)
	status.Tree = true
	if e := backupWrite(filepath.Join(dir, "status.json"), status); e != nil {
		t.Fatal(e)
	}
	backupCall(t, "friend", "", req, 403)
	backupCall(t, "first", "", strings.Replace(req, p, "/", 1), 400)
	id := field(backupCall(t, "first", "", req, 200), "job")
	var q backupRequest
	if e := backupRead(filepath.Join(dir, id+".req"), &q, 4096); e != nil || q.RootID != "fixture-id" {
		t.Fatal(e, q)
	}
	items := []treeEntry{
		{backupItem: backupItem{Path: p + "/deleted", Size: 3}, Offset: 3},
		{backupItem: backupItem{Path: p + "/edit", Size: 3}},
		{backupItem: backupItem{Path: p + "/empty", Dir: true}},
		{backupItem: backupItem{Path: p + "/nested", Dir: true}},
		{backupItem: backupItem{Path: p + "/nested/zero"}, Offset: 6},
	}
	treeFixture(t, dir, id, p, false, items, "")
	preview := treeWait(t, id, "done")
	if preview["canRestore"] != true || preview["size"] != float64(6) || preview["deleted"] != float64(4) || preview["added"] != float64(1) || preview["modified"] != float64(1) || preview["page"] != float64(0) {
		t.Fatal(preview)
	}
	backupCall(t, "first", "?job="+id+"&page=1", "", 400)
	backupCall(t, "other", "?job="+id, "", 404)
	restore := fmt.Sprintf(`{"action":"restore-tree","preview":"%s"}`, id)
	backupCall(t, "other", "", restore, 404)
	policies["fixture"].Folders[0].QuotaBytes = 1
	backupCall(t, "first", "", restore, 507)
	policies["fixture"].Folders[0].QuotaBytes = 1024
	job := field(backupCall(t, "first", "", restore, 200), "job")
	if field(backupCall(t, "first", "", restore, 200), "job") != job {
		t.Fatal("duplicate restore")
	}
	pause := fmt.Sprintf(`{"action":"pause","job":"%s"}`, job)
	backupCall(t, "first", "", pause, 200)
	treeWait(t, job, "paused")
	treeFixture(t, dir, job, p, true, items, "oldxyz")
	backupCall(t, "first", "", strings.Replace(pause, "pause", "resume", 1), 200)
	final := treeWait(t, job, "done")
	dst := field(final, "path")
	if dst != "/Общая/Монтаж (restored "+job[:8]+")" || final["doneFiles"] != float64(3) || final["doneBytes"] != float64(6) || final["doneDirs"] != float64(2) {
		t.Fatal(final)
	}
	if _, e := os.Lstat(filepath.Join(dir, job+".data")); !os.IsNotExist(e) {
		t.Fatal(e)
	}
	fs.mu.Lock()
	defer fs.mu.Unlock()
	if fs.files[dst+"/deleted"] != "xyz" || fs.files[dst+"/edit"] != "old" || fs.files[p+"/edit"] != "v2" || fs.files[dst+"/empty"] != collection || fs.files[dst+"/nested"] != collection {
		t.Fatal(fs.files)
	}
	if b, found := fs.files[dst+"/nested/zero"]; !found || b != "" {
		t.Fatal("zero file missing")
	}
}

func TestTimeMachineLargePreview(t *testing.T) {
	_, _, dir, c := backupSetup(t)
	p := "/Общая/Missing"
	r := httptest.NewRequest("GET", "/", nil)
	j := &backupJob{backupRequest: backupRequest{Job: token()[:32], Path: p, Action: "tree"}, root: "fixture-id", session: "first", dir: dir, tree: &treeWork{}}
	items := make([]treeEntry, 10000)
	for i := range items {
		items[i].Path = fmt.Sprintf("%s/item-%05d", p, i)
		items[i].Size = 1
	}
	h := treeFixture(t, dir, j.Job, p, false, items, "")
	if e := j.compareTree(r, c, h); e != nil {
		t.Fatal(e)
	}
	j.tree.status.State = "done"
	if j.tree.status.CanRestore || j.tree.status.Available != 1024 || j.tree.status.Pages != 50 || j.tree.status.Deleted != 10000 {
		t.Fatal(j.tree.status)
	}
	w := httptest.NewRecorder()
	if e := j.treeStatus(w, r, c, "49"); e != nil {
		t.Fatal(e)
	}
	var result treeResult
	if e := json.Unmarshal(w.Body.Bytes(), &result); e != nil || len(result.Items) != 200 || !strings.HasSuffix(result.Items[199].Path, "item-09999") {
		t.Fatal(e, result.Page)
	}
}

func TestTimeMachineBadTrees(t *testing.T) {
	_, _, dir, _ := backupSetup(t)
	p := "/Общая/Test"
	for _, files := range [][]string{{"/Other"}, {p + "/../escape"}, {p + "/missing/parent"}, {p + "/.Space-fake.part"}, {p + "/Data", p + "/data"}, {p + "/a", p + "/a/b"}} {
		j := &backupJob{backupRequest: backupRequest{Job: token()[:32], Path: p, Action: "tree"}, dir: dir, root: "fixture-id"}
		items := make([]treeEntry, len(files))
		for i, name := range files {
			items[i].Path = name
		}
		resp := treeFixture(t, dir, j.Job, p, false, items, "")
		db, e := openTreeIndex(j, true)
		if e != nil {
			t.Fatal(e)
		}
		_, e = j.indexTree(context.Background(), db, resp)
		db.Close()
		if e == nil {
			t.Fatalf("accepted %v", files)
		}
	}
}

func TestTimeMachineRecoverInterrupted(t *testing.T) {
	_, fs, dir, c := backupSetup(t)
	n := 4
	if os.Getenv("VELDISK_TEST_LARGE_RESTORE") == "1" {
		n = 10000
	}
	policies[c.u].Folders[0].QuotaBytes = 1 << 30
	var puts atomic.Int64
	fileServer(t, func(w http.ResponseWriter, r *http.Request) {
		if r.Method == "PUT" && puts.Add(1) == int64(n/2)+1 {
			w.WriteHeader(503)
			return
		}
		fs.serve(w, r)
	})
	p := "/Общая/Gone"
	j := &backupJob{backupRequest: backupRequest{Job: token()[:32], Path: p, Action: "restore-tree"}, dir: dir, root: "fixture-id", session: "first", tree: &treeWork{}}
	dst := j.destination()
	j.tree.status.Path = dst
	items := make([]treeEntry, n)
	for i := range items {
		items[i].Path = fmt.Sprintf("%s/item-%05d", p, i)
		items[i].Size = 3
		items[i].Offset = int64(i) * 3
	}
	resp := treeFixture(t, dir, j.Job, p, true, items, strings.Repeat("old", n))
	db, e := openTreeIndex(j, true)
	if e != nil {
		t.Fatal(e)
	}
	j.tree.digest, e = j.indexTree(context.Background(), db, resp)
	db.Close()
	if e != nil {
		t.Fatal(e)
	}
	os.Remove(j.file(".preview"))
	r := httptest.NewRequest("GET", "/", nil)
	if e = j.publishTree(r, c, resp); e == nil || j.tree.status.DoneFiles != n/2 {
		t.Fatal(e, j.tree.status)
	}
	fs.mu.Lock()
	fs.files[dst+"/item-00000"] = "new"
	fs.mu.Unlock()
	if e = j.publishTree(r, c, resp); e != treeConflict {
		t.Fatal("different existing file accepted", e)
	}
	fs.mu.Lock()
	if fs.files[dst+"/item-00000"] != "new" {
		t.Fatal("replaced existing data")
	}
	fs.files[dst+"/item-00000"] = "old"
	fs.mu.Unlock()
	if e = j.publishTree(r, c, resp); e != nil {
		t.Fatal(e)
	}
	if puts.Load() != int64(n)+1 || j.tree.status.DoneFiles != n || j.tree.status.DoneBytes != int64(3*n) {
		t.Fatal(puts.Load(), j.tree.status)
	}
	fs.mu.Lock()
	defer fs.mu.Unlock()
	for _, v := range items {
		if fs.files[dst+strings.TrimPrefix(v.Path, p)] != "old" {
			t.Fatal("missing", v.Path)
		}
	}
	t.Log("verified restored bytes after interrupted PUT; successful uploads", n)
}

func TestTimeMachineIdentityAndIntegrity(t *testing.T) {
	_, fs, dir, c := backupSetup(t)
	p := "/Общая/Folder"
	r := httptest.NewRequest("GET", "/", nil)
	j := &backupJob{backupRequest: backupRequest{Job: token()[:32], Path: p, Action: "restore-tree"}, dir: dir, root: "fixture-id", session: "first", tree: &treeWork{}}
	j.tree.status.Path = j.destination()
	items := []treeEntry{{backupItem: backupItem{Path: p + "/file", Size: 3}}}
	response := treeFixture(t, dir, j.Job, p, true, items, "old")
	db, e := openTreeIndex(j, true)
	if e != nil {
		t.Fatal(e)
	}
	j.tree.digest, e = j.indexTree(context.Background(), db, response)
	db.Close()
	if e != nil {
		t.Fatal(e)
	}
	os.Remove(j.file(".preview"))
	original := response
	response.RootID = "other"
	if e = j.publishTree(r, c, response); e != treeInvalid {
		t.Fatal("wrong root", e)
	}
	response = original
	response.ManifestSHA256 = strings.Repeat("1", 64)
	if e = j.publishTree(r, c, response); e != treeInvalid {
		t.Fatal("wrong manifest", e)
	}
	response = original
	response.SHA256 = strings.Repeat("1", 64)
	if e = j.publishTree(r, c, response); e != treeInvalid {
		t.Fatal("wrong payload", e)
	}
	items[0].Modified = 15
	response = treeFixture(t, dir, j.Job, p, true, items, "old")
	if e = j.publishTree(r, c, response); e != treeInvalid {
		t.Fatal("preview no longer matches", e)
	}
	if len(fs.files) != 2 {
		t.Fatal(fs.files)
	}
	if e = os.WriteFile("access.json", []byte(strings.Replace(backupTestConfig, "fixture-id", "other-id", 1)), 0600); e != nil {
		t.Fatal(e)
	}
	if _, e = j.treeQuota(c); e != denied {
		t.Fatal("root replacement", e)
	}
}

func TestTimeMachinePauseWhileStaging(t *testing.T) {
	_, _, dir, c := backupSetup(t)
	ctx, pause := context.WithCancel(context.Background())
	defer pause()
	var staged, removed atomic.Bool
	done := make(chan struct{})
	fileServer(t, func(w http.ResponseWriter, r *http.Request) {
		switch r.Method {
		case "PUT":
			defer close(done)
			pause()
			select {
			case <-r.Context().Done():
			case <-time.After(100 * time.Millisecond):
			}
			staged.Store(true)
			w.WriteHeader(201)
		case "DELETE":
			removed.Store(staged.Swap(false))
			w.WriteHeader(204)
		default:
			t.Errorf("unexpected request during pause: %s", r.Method)
			w.WriteHeader(400)
		}
	})
	f, err := os.CreateTemp(dir, "payload")
	if err != nil {
		t.Fatal(err)
	}
	defer f.Close()
	j := new(backupJob)
	r := httptest.NewRequest("GET", "/", nil).WithContext(ctx)
	err = j.copyTreeEntry(r, c, f, treeEntry{}, "/Общая/item", false, make([]byte, 128))
	if ctx.Err() == nil || err == nil {
		t.Fatal("pause ignored", err)
	}
	<-done
	if staged.Load() || !removed.Load() {
		t.Fatal("staged file left after pause")
	}
}
