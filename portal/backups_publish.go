package main

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"io"
	"net/http"
	"os"
	"path"
	"time"
)

// All writes go into a new directory. A pause leaves previously committed
// files there, and a retry verifies them instead of replacing them.
func (j *backupJob) publishTree(r *http.Request, c credentials, response backupResponse) error {
	t := j.tree
	t.mu.Lock()
	dst, identity := t.status.Path, t.digest
	t.status.Phase = "restore"
	t.status.DoneFiles, t.status.DoneDirs, t.status.DoneBytes = 0, 0, 0
	t.mu.Unlock()
	if !validBackupPath(dst) || dst != j.destination() || !snapshotID.MatchString(response.SHA256) {
		return treeInvalid
	}
	db, e := openTreeIndex(j, true)
	if e != nil {
		return e
	}
	defer os.Remove(j.file(".preview"))
	defer db.Close()
	digest, e := j.indexTree(r.Context(), db, response)
	if e != nil {
		return e
	}
	if digest != identity {
		return treeInvalid
	}
	f, e := openTreeFile(j.file(".data"), response.Size)
	if e != nil {
		return e
	}
	defer f.Close()
	if info, e := f.Stat(); e != nil || info.Size() != response.Size {
		return treeInvalid
	}
	buf := make([]byte, 64<<10)
	if e = treeDigest(r.Context(), f, response.Size, response.SHA256, buf); e != nil {
		return e
	}
	available, e := j.treeQuota(c)
	if e != nil {
		return e
	}
	retry := t.created
	if !retry {
		if available < response.Size {
			return upstreamError(507)
		}
		e = browserChange(r, c, "MKCOL", dst, "", 0, func() error {
			if !j.authorized(c) {
				return denied
			}
			return mutate(r, c, "MKCOL", dst, "")
		})
		if e != nil {
			return e
		}
		t.created = true
		changed()
	}
	unlock, e := lockPaths(r.Context(), false, dst)
	if e != nil {
		return e
	}
	defer unlock()
	if !j.authorized(c) {
		return denied
	}
	if retry {
		root, e := davItems(r, c, dst, true, true)
		if e != nil {
			return e
		}
		if !root[0].Dir {
			return treeConflict
		}
	}
	rows, e := db.Query("SELECT p,dir,n,off,digest FROM items ORDER BY p")
	if e != nil {
		return e
	}
	defer rows.Close()
	defer changed()
	for rows.Next() {
		var v treeEntry
		if e = rows.Scan(&v.Path, &v.Dir, &v.Size, &v.Offset, &v.SHA256); e != nil {
			return e
		}
		target := dst + v.Path[len(j.Path):]
		if !validBackupPath(target) {
			return treeInvalid
		}
		if e = r.Context().Err(); e != nil {
			return e
		}
		if !j.authorized(c) {
			return denied
		}
		if code := checkPolicy(c.u, target, 0, true); code != 200 {
			return upstreamError(code)
		}
		if e = j.copyTreeEntry(r, c, f, v, target, retry, buf); e != nil {
			return e
		}
		t.mu.Lock()
		if v.Dir {
			t.status.DoneDirs++
		} else {
			t.status.DoneFiles++
			t.status.DoneBytes += v.Size
		}
		t.mu.Unlock()
	}
	return rows.Err()
}

func treeDigest(ctx context.Context, src io.Reader, n int64, want string, buf []byte) error {
	h := sha256.New()
	var total int64
	for {
		if e := ctx.Err(); e != nil {
			return e
		}
		count, e := src.Read(buf)
		if count > 0 {
			total += int64(count)
			if total > n {
				return treeInvalid
			}
			h.Write(buf[:count])
		}
		if e == io.EOF {
			break
		}
		if e != nil {
			return e
		}
	}
	if total != n || hex.EncodeToString(h.Sum(nil)) != want {
		return treeInvalid
	}
	return nil
}

func verifyTreeTarget(r *http.Request, c credentials, p string, v treeEntry, buf []byte) error {
	res, e := davRequest(r, c, "GET", p, nil, nil)
	if e != nil {
		return e
	}
	defer res.Body.Close()
	return treeDigest(r.Context(), res.Body, v.Size, v.SHA256, buf)
}

func (j *backupJob) copyTreeEntry(r *http.Request, c credentials, f *os.File, v treeEntry, target string, retry bool, buf []byte) error {
	if retry {
		items, e := davItems(r, c, target, true, true)
		if e == nil {
			if items[0].Dir != v.Dir || !v.Dir && items[0].Size != v.Size {
				return treeConflict
			}
			if v.Dir {
				return nil
			}
			e = verifyTreeTarget(r, c, target, v, buf)
			if e == treeInvalid {
				return treeConflict
			}
			return e
		}
		if !missing(e) {
			return e
		}
	}
	if v.Dir {
		return mutate(r, c, "MKCOL", target, "")
	}
	if code := checkPolicy(c.u, target, v.Size, true); code != 200 {
		return upstreamError(code)
	}
	tmp := path.Join(path.Dir(target), ".space-"+token()+".part")
	if !validPath(tmp, true) {
		return treeInvalid
	}
	// Do not race a pause-triggered DELETE against an in-flight PUT.
	// Keep the job deadline and observe a pause before verifying or moving.
	if err := r.Context().Err(); err != nil {
		return err
	}
	deadline, ok := r.Context().Deadline()
	if !ok {
		deadline = time.Now().Add(2 * time.Hour)
	}
	putCtx, cancel := context.WithDeadline(context.WithoutCancel(r.Context()), deadline)
	defer cancel()
	put := r.Clone(putCtx)
	put.ContentLength = v.Size
	body := io.NewSectionReader(f, v.Offset, v.Size)
	res, e := davRequest(put, c, "PUT", tmp, body, map[string]string{"If-None-Match": "*", "Content-Type": "application/octet-stream"})
	if p, ok := e.(problem); ok && p.code == 412 {
		return treeConflict
	}
	committed := false
	defer func() {
		if !committed {
			ctx, cancel := context.WithTimeout(context.WithoutCancel(r.Context()), 30*time.Second)
			defer cancel()
			_ = mutate(r.WithContext(ctx), c, "DELETE", tmp, "")
		}
	}()
	if e != nil {
		return e
	}
	res.Body.Close()
	if e = r.Context().Err(); e != nil {
		return e
	}
	if e = verifyTreeTarget(r, c, tmp, v, buf); e != nil {
		return e
	}
	if !j.authorized(c) {
		return denied
	}
	if e = mutate(r, c, "MOVE", tmp, target); e != nil {
		if p, ok := e.(problem); ok && p.code == 412 {
			return treeConflict
		}
		return e
	}
	committed = true
	return nil
}
