package main

import (
	"archive/zip"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"io"
	"net/http"
	"os"
	"path"
	"strings"
	"time"
)

type deliveryEntry struct {
	Path   string `json:"path"`
	Size   int64  `json:"size"`
	SHA256 string `json:"sha256"`
	tag    string
}
type deliveryManifest struct {
	Files []deliveryEntry `json:"files"`
	Dirs  []string        `json:"dirs"`
}

func enumerateDelivery(r *http.Request, c credentials, p string) (deliveryManifest, int64, error) {
	ctx, cancel := context.WithTimeout(r.Context(), 2*time.Minute)
	defer cancel()
	req := r.WithContext(ctx)
	entries, err := davItems(req, c, p, true, true)
	if err != nil {
		return deliveryManifest{}, 0, err
	}
	if len(entries) != 1 || !entries[0].Dir {
		return deliveryManifest{}, 0, bad
	}
	m := deliveryManifest{Files: []deliveryEntry{}, Dirs: []string{""}}
	// Bound both the work queue and all retained DAV and ZIP names.
	var names int
	estimate := int64(512)
	for i := 0; i < len(m.Dirs); i++ {
		parent := path.Join(p, m.Dirs[i])
		seen := map[string]bool{}
		var invalid error
		_, err = readDAVItems(req, c, parent, false, true, func(full string, child fileItem, tag string) {
			if invalid != nil || liveHidden(full) {
				return
			}
			key := strings.ToLower(child.Name)
			if seen[key] || !validSendName(child.Name) {
				invalid = bad
				return
			}
			seen[key] = true
			name := strings.TrimPrefix(full, p+"/")
			names += len(name) + len(tag)
			if names > 8<<20 {
				invalid = upstreamError(413)
				return
			}
			// Two ZIP names, a JSON path (at most six bytes per byte)
			// and fixed headers, hashes and descriptors.
			estimate += int64(512 + 8*len(name))
			if child.Dir {
				if len(m.Dirs) > 1024 {
					invalid = upstreamError(413)
					return
				}
				m.Dirs = append(m.Dirs, name)
				return
			}
			if !strongTag(tag) || len(m.Files) >= 10000 || child.Size > (1<<55)-estimate {
				invalid = bad
				return
			}
			estimate += child.Size
			m.Files = append(m.Files, deliveryEntry{Path: name, Size: child.Size, tag: tag})
		})
		if err != nil {
			return m, 0, err
		}
		if invalid != nil {
			return m, 0, invalid
		}
	}
	m.Dirs = m.Dirs[1:]
	return m, estimate, nil
}

func (s *deliveryStore) reserve(v deliveryItem, n int64) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	var used, owned, pending int64
	err := s.db.QueryRow("SELECT coalesce(sum(reserved),0),coalesce(sum(CASE WHEN sender=? THEN reserved ELSE 0 END),0),coalesce(sum(CASE WHEN status='preparing' THEN reserved ELSE 0 END),0) FROM packages", v.Sender).Scan(&used, &owned, &pending)
	if err != nil {
		return err
	}
	if n > s.capacity-used || n > s.budget-owned || !enoughSpace(s.dir, n+pending) {
		return deliverySpace
	}
	result, err := s.db.Exec("UPDATE packages SET reserved=? WHERE id=? AND status='preparing'", n, v.ID)
	if err != nil {
		return err
	}
	if changed, _ := result.RowsAffected(); changed != 1 {
		return deliveryGone
	}
	return nil
}

func (f *deliveryEntry) copy(r *http.Request, c credentials, root string, z *zip.Writer, buf []byte) error {
	p := root + "/" + f.Path
	res, err := davRequest(r, c, "GET", p, nil, map[string]string{"If-Match": f.tag})
	if err != nil {
		return err
	}
	defer res.Body.Close()
	if res.Header.Get("ETag") != f.tag || res.ContentLength != f.Size {
		return readyConflict(r, p)
	}
	entry, err := z.CreateHeader(&zip.FileHeader{Name: f.Path, Method: zip.Store})
	if err != nil {
		return err
	}
	digest := sha256.New()
	n, err := io.CopyBuffer(io.MultiWriter(entry, digest), io.LimitReader(res.Body, f.Size+1), buf)
	if err != nil {
		return err
	}
	if n != f.Size {
		return readyConflict(r, p)
	}
	tag, size, err := quickHead(r, c, p)
	if err != nil {
		return err
	}
	if tag != f.tag || size != f.Size {
		return readyConflict(r, p)
	}
	f.SHA256 = hex.EncodeToString(digest.Sum(nil))
	return nil
}

func (s *deliveryStore) archive(r *http.Request, c credentials, v *deliveryItem, m deliveryManifest, estimate int64) error {
	if err := s.reserve(*v, estimate); err != nil {
		return err
	}
	tmp := s.file(v.ID, ".part")
	file, err := os.OpenFile(tmp, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
	if err != nil {
		return err
	}
	defer file.Close()
	hash := sha256.New()
	z := zip.NewWriter(io.MultiWriter(file, hash))
	for _, name := range m.Dirs {
		if _, err = z.CreateHeader(&zip.FileHeader{Name: name + "/", Method: zip.Store}); err != nil {
			return err
		}
	}
	buf := make([]byte, 128<<10)
	for i := range m.Files {
		if err = m.Files[i].copy(r, c, v.Path, z, buf); err != nil {
			return err
		}
	}
	if err = z.Close(); err != nil {
		return err
	}
	if err = file.Sync(); err != nil {
		return err
	}
	size, err := file.Seek(0, io.SeekCurrent)
	if err != nil {
		return err
	}
	if size > estimate {
		return deliverySpace
	}
	if err = file.Close(); err != nil {
		return err
	}
	if err = os.Rename(tmp, s.file(v.ID, ".zip")); err != nil {
		return err
	}
	meta, err := os.OpenFile(s.file(v.ID, ".json"), os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
	if err != nil {
		return err
	}
	defer meta.Close()
	if err = json.NewEncoder(meta).Encode(m); err != nil {
		return err
	}
	if err = meta.Sync(); err != nil {
		return err
	}
	metaSize, err := meta.Seek(0, io.SeekCurrent)
	if err != nil {
		return err
	}
	if metaSize+size > estimate {
		return deliverySpace
	}
	if err = meta.Close(); err != nil {
		return err
	}
	if err = syncArchiveDir(s.dir); err != nil {
		return err
	}
	v.Files = len(m.Files)
	v.Size = size
	v.reserved = size + metaSize
	v.SHA256 = hex.EncodeToString(hash.Sum(nil))
	return nil
}

func (s *deliveryStore) build(r *http.Request, c credentials, v deliveryItem, users []string, unlock func()) {
	defer s.wg.Done()
	manifest, estimate, err := enumerateDelivery(r, c, v.Path)
	unlock()
	if err == nil {
		err = s.archive(r, c, &v, manifest, estimate)
	}
	// Only commit a complete archive if the same source grant still exists.
	if err == nil {
		scope, _, e := (&readyBatch{Path: v.Path, Members: users}).access(c.u)
		if e != nil || scope != v.scope {
			err = denied
		}
	}
	s.mu.Lock()
	if err == nil && r.Context().Err() == nil {
		var n int64
		result, e := s.db.Exec(`UPDATE packages SET status='ready',size=?,reserved=?,files=?,sha=? WHERE id=? AND status='preparing' AND expires>?
 AND NOT EXISTS(SELECT 1 FROM withdrawals WHERE id=?)`, v.Size, v.reserved, v.Files, v.SHA256, v.ID, time.Now().UnixMilli(), v.ID)
		if e == nil {
			n, e = result.RowsAffected()
		}
		if e != nil || n != 1 {
			err = deliveryGone
		}
	} else {
		err = deliveryGone
	}
	if err != nil {
		_, _ = s.db.Exec("UPDATE packages SET status='failed' WHERE id=? AND status='preparing'", v.ID)
		_ = s.discard(v.ID)
	}
	s.jobs[v.ID]()
	delete(s.jobs, v.ID)
	s.mu.Unlock()
	if err == nil {
		for _, u := range users {
			personalNotice(u, readyNotice, "Veldisk Delivery · "+v.Sender, v.Name, v.scope, 0)
		}
	}
	changed()
}
