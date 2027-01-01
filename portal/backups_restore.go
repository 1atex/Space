package main

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"io"
	"log"
	"net/http"
	"os"
	"path"
	"strings"
	"time"
	"unicode/utf8"
)

func (j *backupJob) destination() string {
	leaf := path.Base(j.Path)
	ext := path.Ext(leaf)
	if len(ext) >= 60 || ext == leaf {
		ext = ""
	}
	name := strings.TrimSuffix(leaf, ext)
	suffix := " (restored " + j.Job[:8] + ")" + ext
	for len(name)+len(suffix) > 255 {
		_, n := utf8.DecodeLastRuneInString(name)
		name = name[:len(name)-n]
	}
	return "/" + liveRoot(j.Path) + "/" + name + suffix
}

func (j *backupJob) authorized(c credentials) bool {
	authMu.Lock()
	active, ok := sessions[j.session]
	authMu.Unlock()
	if !ok || active != c || time.Now().After(c.until) {
		return false
	}
	cfg, err := memberReadConfig()
	return err == nil && cfg.Owner == c.u && j.root != "" && backupRoot(cfg, j.Path) == j.root
}

func (j *backupJob) awaitFile(r *http.Request, c credentials) {
	ctx, cancel := context.WithDeadline(r.Context(), j.expires)
	defer cancel()
	ticker := time.NewTicker(time.Second)
	defer ticker.Stop()
	result := backupResult{State: "error", Error: "failed"}
	for ctx.Err() == nil {
		select {
		case <-ctx.Done():
			return
		case <-ticker.C:
		}
		response, err := j.read()
		if err == nil && (response.State == "running" || response.State == "queued") {
			continue
		}
		if err == nil && response.State == "error" {
			return
		}
		if err == nil && response.State == "ready" {
			err = j.restore(r.WithContext(ctx), c, response)
			if err == nil {
				result = backupResult{State: "done", Path: j.destination()}
			} else if p, ok := err.(problem); ok && p.code == 507 {
				result.Error = "no_space"
			}
		}
		os.Remove(j.file(".data"))
		if backupWrite(j.file(".json"), result) != nil {
			log.Print("Space: could not report backup restore result")
		}
		return
	}
}

func (j *backupJob) restore(r *http.Request, c credentials, data backupResponse) error {
	if data.Path != j.Path || j.root != data.RootID || data.Size < 0 || data.Size > 64<<30 || !snapshotID.MatchString(data.SHA256) {
		return bad
	}
	if !j.authorized(c) {
		return denied
	}
	filename := j.file(".data")
	info, e := os.Lstat(filename)
	if e != nil || !info.Mode().IsRegular() || info.Size() != data.Size {
		return bad
	}
	f, e := os.Open(filename)
	if e != nil {
		return e
	}
	defer f.Close()
	if current, e := f.Stat(); e != nil || !os.SameFile(info, current) {
		return bad
	}
	dst := j.destination()
	if !validBackupPath(dst) {
		return bad
	}
	if code := checkPolicy(c.u, dst, data.Size, true); code != 200 {
		return upstreamError(code)
	}

	// Lock the temporary sibling as well as the final path. A root rename
	// must wait until the hidden PUT is committed or removed.
	tmp := path.Join(path.Dir(dst), ".space-"+token()+".part")
	unlock, e := lockPaths(r.Context(), false, tmp)
	if e != nil {
		return e
	}
	defer unlock()
	if !j.authorized(c) {
		return denied
	}
	req := r.Clone(r.Context())
	req.ContentLength = data.Size
	digest := sha256.New()
	res, e := davRequest(req, c, "PUT", tmp, io.TeeReader(f, digest), map[string]string{"If-None-Match": "*", "Content-Type": "application/octet-stream"})
	if e != nil {
		return e
	}
	res.Body.Close()
	committed := false
	defer func() {
		if !committed {
			ctx, cancel := context.WithTimeout(context.WithoutCancel(r.Context()), 30*time.Second)
			defer cancel()
			_ = mutate(r.WithContext(ctx), c, "DELETE", tmp, "")
		}
	}()
	if data.SHA256 != hex.EncodeToString(digest.Sum(nil)) {
		return bad
	}
	e = browserChange(r, c, "PUT", dst, "", data.Size, func() error {
		if !j.authorized(c) {
			return denied
		}
		if _, err := findFiles(r, c, dst, true); !missing(err) {
			if err == nil {
				return upstreamError(412)
			}
			return err
		}
		return mutate(r, c, "MOVE", tmp, dst)
	})
	if e != nil {
		return e
	}
	committed = true
	changed()
	return nil
}
