package main

import (
	"context"
	"database/sql"
	"errors"
	"net/http"
	"os"
	"strconv"
	"sync"
	"time"
)

const (
	treeLimit    = 50000
	treeBytes    = 64 << 30
	treeManifest = 32 << 20
	treePage     = 200
)

type treeChange struct {
	backupItem
	Change string `json:"change"`
}

type treeResult struct {
	State      string       `json:"state"`
	Phase      string       `json:"phase"`
	Path       string       `json:"path"`
	Error      string       `json:"error,omitempty"`
	Files      int          `json:"files"`
	Dirs       int          `json:"dirs"`
	Size       int64        `json:"size"`
	DoneFiles  int          `json:"doneFiles"`
	DoneDirs   int          `json:"doneDirs"`
	DoneBytes  int64        `json:"doneBytes"`
	Available  int64        `json:"availableBytes"`
	CanRestore bool         `json:"canRestore"`
	Added      int          `json:"added"`
	Deleted    int          `json:"deleted"`
	Modified   int          `json:"modified"`
	Same       int          `json:"same"`
	Retryable  bool         `json:"retryable"`
	Page       int          `json:"page"`
	Pages      int          `json:"pages"`
	Items      []treeChange `json:"items,omitempty"`
}

type treeWork struct {
	mu        sync.Mutex
	status    treeResult
	digest    string
	restoreID string
	cancel    context.CancelFunc
	created   bool
}

type treeError string

func (e treeError) Error() string { return string(e) }

const (
	treeInvalid  treeError = "tree_invalid"
	treeConflict treeError = "tree_conflict"
	treeMany     treeError = "tree_many"
)

func (j *backupJob) treeQuota(c credentials) (int64, error) {
	if !j.authorized(c) {
		return 0, denied
	}
	a, e := rights(c.u)
	if e != nil || !a.Owner {
		return 0, denied
	}
	for _, f := range a.Folders {
		if f.Name == liveRoot(j.Path) && f.Role == "write" && f.Kind == "" && f.WorkspaceID == "" && (f.ID == "" || f.ID == j.root) {
			return max(0, f.QuotaBytes-f.UsedBytes), nil
		}
	}
	return 0, denied
}

func (j *backupJob) treeStatus(w http.ResponseWriter, r *http.Request, c credentials, pageText string) error {
	if _, err := j.treeQuota(c); err != nil {
		return err
	}
	j.tree.mu.Lock()
	out := j.tree.status
	j.tree.mu.Unlock()
	if pageText != "" {
		n, e := strconv.Atoi(pageText)
		if e != nil || n < 0 || n >= max(1, out.Pages) {
			return bad
		}
		out.Page = n
	}
	if j.Action == "tree" && out.State == "done" {
		db, e := openTreeIndex(j, false)
		if e != nil {
			return e
		}
		defer db.Close()
		rows, e := db.Query("SELECT p,dir,n,mtime,kind FROM items ORDER BY kind,p LIMIT ? OFFSET ?", treePage, out.Page*treePage)
		if e != nil {
			return e
		}
		defer rows.Close()
		for rows.Next() {
			var item treeChange
			var k int
			if e = rows.Scan(&item.Path, &item.Dir, &item.Size, &item.Modified, &k); e != nil {
				return e
			}
			if k < 0 || k > 3 || !validBackupPath(item.Path) {
				return bad
			}
			item.Change = []string{"deleted", "modified", "added", "same"}[k]
			out.Items = append(out.Items, item)
		}
		if e = rows.Err(); e != nil {
			return e
		}
	}
	out.Error = backupMessage(r, out.Error)
	respond(w, 200, out)
	return nil
}

func treeControl(w http.ResponseWriter, r *http.Request, c credentials, dir string, d map[string]any) error {
	if len(d) != 2 {
		return bad
	}
	action := field(d, "action")
	id := field(d, "job")
	if action == "restore-tree" {
		id = field(d, "preview")
	}
	backupJobs.Lock()
	j := backupJobs.byID[id]
	backupJobs.Unlock()
	if j == nil || j.tree == nil || j.session != sid(r) || j.dir != dir || time.Now().After(j.expires) {
		return upstreamError(404)
	}
	available, e := j.treeQuota(c)
	if e != nil {
		return e
	}
	t := j.tree
	t.mu.Lock()
	defer t.mu.Unlock()
	result := j.Job
	if action == "restore-tree" {
		if j.Action != "tree" || t.status.State != "done" {
			return bad
		}
		if t.restoreID != "" {
			result = t.restoreID
		} else {
			if !t.status.CanRestore || available < t.status.Size {
				return problem{507, backupMessage(r, "tree_quota")}
			}
			if !currentBackupStatus(j.dir).Tree {
				return problem{409, backupMessage(r, "tree_unsupported")}
			}
			next := &backupJob{backupRequest: j.backupRequest, dir: dir, root: j.root, session: j.session, expires: time.Now().Add(backupLifetime)}
			next.Job = token()[:32]
			next.Action = action
			next.tree = &treeWork{digest: t.digest, status: treeResult{State: "queued", Phase: "prepare", Path: next.destination(), Size: t.status.Size, Files: t.status.Files, Dirs: t.status.Dirs}}
			if err := next.submit(); err != nil {
				return err
			}
			result = next.Job
			t.restoreID = result
			next.startTree(r, c)
		}
	} else {
		if j.Action != "restore-tree" {
			return bad
		}
		switch action {
		case "pause":
			if t.cancel != nil {
				t.cancel()
			} else if t.status.State != "paused" {
				return upstreamError(409)
			}
		case "resume":
			if t.cancel == nil && (t.status.State == "paused" || t.status.Retryable) {
				j.startTree(r, c)
			} else if t.cancel == nil {
				return upstreamError(409)
			}
		default:
			return bad
		}
	}
	respond(w, 200, map[string]string{"job": result})
	return nil
}

// Start only before exposing a new job or with tree.mu held for a retry.
func (j *backupJob) startTree(r *http.Request, c credentials) {
	t := j.tree
	ctx, cancel := context.WithDeadline(context.Background(), j.expires)
	t.cancel = cancel
	t.status.State = "running"
	t.status.Error = ""
	t.status.Retryable = false
	request := r.Clone(ctx)
	go func() {
		defer cancel()
		err := j.runTree(request, c)
		t.mu.Lock()
		t.cancel = nil
		s := &t.status
		switch {
		case err == nil:
			s.State = "done"
		case errors.Is(ctx.Err(), context.Canceled):
			s.State = "paused"
		default:
			s.State = "error"
			s.Error = "failed"
			switch v := err.(type) {
			case treeError:
				s.Error = string(v)
				if s.Error == "too_large" {
					s.Error = "tree_large"
				}
			case problem:
				if v.code == 507 {
					s.Error = "tree_quota"
				}
				s.Retryable = v.code == 423 || v.code == 507 || v.code >= 500 || v.code == 429
			default:
				s.Retryable = true
			}
			s.Retryable = s.Retryable && j.Action == "restore-tree" && s.Phase == "restore" && time.Now().Before(j.expires)
		}
		finished := s.State != "paused" && !s.Retryable
		if finished {
			os.Remove(j.file(".data"))
			os.Remove(j.file(".manifest"))
			if j.Action != "tree" || s.State != "done" {
				os.Remove(j.file(".preview"))
			}
		}
		if finished {
			backupJobs.Lock()
			j.finished = true
			backupJobs.Unlock()
		}
		t.mu.Unlock()
	}()
}

func (j *backupJob) runTree(r *http.Request, c credentials) error {
	tick := time.NewTicker(time.Second)
	defer tick.Stop()
	for {
		select {
		case <-r.Context().Done():
			return r.Context().Err()
		case <-tick.C:
		}
		if !j.authorized(c) {
			return denied
		}
		response, e := j.read()
		if e != nil {
			return e
		}
		switch response.State {
		case "running", "queued":
			var progress backupResponse
			if j.Action == "restore-tree" && backupRead(j.file(".progress"), &progress, 4096) == nil {
				t := j.tree
				t.mu.Lock()
				if t.status.Phase == "prepare" {
					t.status.DoneFiles = max(0, min(progress.Files, t.status.Files))
					t.status.DoneDirs = max(0, min(progress.Dirs, t.status.Dirs))
					t.status.DoneBytes = max(0, min(progress.Size, t.status.Size))
				}
				t.mu.Unlock()
			}
		case "ready":
			if j.Action == "tree" {
				return j.compareTree(r, c, response)
			}
			return j.publishTree(r, c, response)
		case "error":
			if response.Error == "" {
				return treeInvalid
			}
			return treeError(response.Error)
		default:
			return bad
		}
	}
}

func openTreeIndex(j *backupJob, create bool) (*sql.DB, error) {
	name := j.file(".preview")
	if create {
		f, e := os.OpenFile(name, os.O_CREATE|os.O_EXCL|os.O_RDWR, 0600)
		if e != nil {
			return nil, e
		}
		if e = f.Close(); e != nil {
			return nil, e
		}
	} else if info, e := os.Lstat(name); e != nil || !info.Mode().IsRegular() {
		return nil, treeInvalid
	}
	db, e := sql.Open("sqlite", name)
	if e != nil {
		return nil, e
	}
	db.SetMaxOpenConns(1)
	if _, e = db.Exec("PRAGMA cache_size=-1536;PRAGMA temp_store=FILE;PRAGMA journal_mode=OFF;PRAGMA synchronous=OFF"); e != nil {
		db.Close()
		return nil, e
	}
	return db, nil
}
