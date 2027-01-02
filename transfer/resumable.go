package transfer

import (
	"bytes"
	"context"
	"crypto/rand"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"hash"
	"io"
	"net/http"
	"os"
	"path"
	"strconv"
	"strings"
	"time"
)

func (g *gateway) check(ctx context.Context, p, auth string) int {
	select {
	case g.probes <- struct{}{}:
		defer func() { <-g.probes }()
	default:
		return 429
	}
	parent := path.Dir(p)
	if parent != "/" {
		parent += "/"
	}
	ctx, cancel := context.WithTimeout(ctx, 20*time.Second)
	defer cancel()
	req := g.davRequest(ctx, "PROPFIND", parent, auth, nil)
	req.Header.Set("Depth", "0")
	return g.upstream(req)
}

func (g *gateway) oldSize(ctx context.Context, p, auth string, overwrite bool) (int64, int) {
	ctx, cancel := context.WithTimeout(ctx, 20*time.Second)
	defer cancel()
	resp, err := g.http.Do(g.davRequest(ctx, "HEAD", p, auth, nil))
	if err != nil {
		return 0, 502
	}
	defer resp.Body.Close()
	switch resp.StatusCode {
	case 404:
		return 0, 200
	case 200:
		if !overwrite {
			return 0, 412
		}
		return max(resp.ContentLength, 0), 200
	case 401, 403, 429:
		return 0, resp.StatusCode
	default:
		return 0, 502
	}
}

func setProgress(w http.ResponseWriter, v receipt) {
	if v.Base != "" {
		w.Header().Set("X-Space-Guard", "1")
	}
	if v.OriginalPath != "" {
		w.Header().Set("X-Space-Conflict", base64.RawURLEncoding.EncodeToString([]byte(v.Path)))
	}
	w.Header().Set("X-Space-Offset", strconv.FormatInt(v.Offset, 10))
	if v.Done {
		w.Header().Set("X-Space-Done", "1")
	} else {
		w.Header().Set("X-Space-Done", "0")
	}
}
func (g *gateway) SetActivity(fn func(string, string, string, int64, int64)) { g.onActivity = fn }

func parseNumber(r *http.Request, name string) (int64, bool) {
	n, e := strconv.ParseInt(r.Header.Get("X-Space-"+name), 10, 64)
	return n, e == nil && n >= 0 && n <= maxFile
}

func (g *gateway) resumable(w http.ResponseWriter, r *http.Request, user string) int {
	s := g.store
	action := strings.TrimPrefix(r.URL.Path, prefix+"v2/")
	id := r.Header.Get("X-Space-Session")
	auth := r.Header.Get("Authorization")
	if !sessionID.MatchString(id) || len(r.Header.Values("X-Space-Session")) != 1 ||
		len(user) > 255 || strings.TrimSpace(user) != user {
		return 400
	}
	switch action {
	case "start", "status", "finish", "read", "cancel", "reuse":
		if r.ContentLength != 0 {
			return 400
		}
	case "chunk":
		if r.ContentLength <= 0 || r.ContentLength > maxChunk {
			return 400
		}
	default:
		return 404
	}
	j := s.lookup(id)
	checked := false
	var p string
	var total int64
	overwrite := r.Header.Get("X-Space-Overwrite") == "1"
	base := r.Header.Get("X-Space-Base")
	keepBoth := !overwrite && r.Header.Get("X-Space-Keep-Both") == "1"
	if action == "start" {
		if len(r.Header.Values("X-Space-Base")) > 1 || base != "" && (!overwrite || !validBase(base)) {
			return 400
		}
		if base != "" && g.beginPublish == nil {
			return 501
		}
		raw, err := base64.RawURLEncoding.Strict().DecodeString(r.Header.Get("X-Space-Path"))
		p = string(raw)
		if err != nil || !validPath(p) || path.Dir(p) == "/" {
			return 400
		}
		var valid bool
		total, valid = parseNumber(r, "Size")
		if !valid && r.Header.Get("X-Space-Size") != "-1" {
			return 400
		}
		if j == nil {
			if code := g.check(r.Context(), p, auth); code != 204 {
				return code
			}
			if code := g.allowed(user, p, 0, true); code != 200 {
				return code
			}
			checked = true
			old, code := g.oldSize(r.Context(), p, auth, overwrite)
			if code == 412 && keepBoth {
				code = 200
			}
			if code != 200 {
				return code
			}
			if code = g.allowed(user, p, max(0, total-old), true); code != 200 {
				return code
			}
			var nonce [24]byte
			rand.Read(nonce[:])
			j, code = s.create(receipt{ID: id, User: user, Path: p, Total: total, Overwrite: overwrite, Base: base, KeepBoth: keepBoth,
				OldSize: old, Temp: hex.EncodeToString(nonce[:]), Updated: time.Now().Unix()})
			if code != 200 {
				return code
			}
			// Another start may have won the creation race. Check its binding below.
		}
	}
	if j == nil {
		// The Windows client can issue a link before the first byte has been
		// submitted. Cancellation still has to authenticate and revoke that link.
		if action == "cancel" && g.onCancel != nil {
			if code := g.check(r.Context(), "/", auth); code != 204 {
				return code
			}
			if g.onCancel(user, id) != nil {
				return 503
			}
		}
		return 404
	}
	j.mu.Lock()
	v := j.state
	j.mu.Unlock()
	if v.User != user {
		return 404
	}
	probe := v.Path
	if action == "cancel" {
		probe = "/"
	}
	if !checked {
		if code := g.check(r.Context(), probe, auth); code != 204 {
			return code
		}
	}
	if action == "start" && (v.requestedPath() != p || (v.Overwrite || v.Base != "") != overwrite || v.Total != total || v.Base != base) {
		return 409
	}
	if action != "cancel" {
		write := !v.Done && action != "status" && action != "read"
		if code := g.allowed(user, v.Path, 0, write); code != 200 {
			return code
		}
	}
	j.mu.Lock()
	defer j.mu.Unlock()
	if j.removed {
		return 404
	}
	v = j.state
	setProgress(w, v)
	switch action {
	case "start":
		w.Header().Set("X-Space-Delta", "1")
		w.Header().Set("X-Space-Delta-Base", strconv.FormatInt(v.OldSize, 10))
		return 200
	case "status":
		return 200
	case "read":
		if v.Done {
			return 409
		}
		off, ok := parseNumber(r, "Offset")
		n, valid := parseNumber(r, "Length")
		if !ok || !valid || n < 1 || n > maxChunk || off+n > v.Offset {
			return 416
		}
		f, err := os.Open(s.file(id, ".part"))
		if err != nil {
			return 500
		}
		defer f.Close()
		w.Header().Set("Content-Length", strconv.FormatInt(n, 10))
		w.Header().Set("Content-Type", "application/octet-stream")
		w.Header().Set("X-Content-Type-Options", "nosniff")
		w.Header().Set("Content-Security-Policy", "default-src 'none'; sandbox")
		w.WriteHeader(200)
		_, _ = io.CopyN(w, io.NewSectionReader(f, off, n), n)
		return 0
	case "cancel":
		if j.busy || v.Done {
			return 409
		}
		if g.onCancel != nil && g.onCancel(user, id) != nil {
			return 503
		}
		if g.onActivity != nil {
			g.onActivity(id, user, v.Path, -1, 0)
		}
		return s.retire(j, true)
	case "chunk", "reuse":
		if j.busy || v.Done || v.Publishing {
			return 409
		}
		off, ok := parseNumber(r, "Offset")
		n := r.ContentLength
		reuse := action == "reuse"
		if reuse {
			var valid bool
			n, valid = parseNumber(r, "Length")
			if !valid || n < 1 || n > maxChunk || len(r.Header.Values("X-Space-Length")) != 1 ||
				len(r.Header.Values("X-Space-Offset")) != 1 || len(r.Header.Values("X-Space-Chunk-SHA256")) != 1 {
				return 400
			}
		}
		end := off + n
		if !ok || off > v.Offset || (off < v.Offset && end > v.Offset) || end > maxFile || v.Total >= 0 && end > v.Total {
			return 409
		}
		code := g.appendChunk(r, j, off, n, reuse)
		if code == 200 && g.onActivity != nil {
			total := v.Total
			if n, ok := parseNumber(r, "Expected"); ok && n >= j.state.Offset {
				total = n
			}
			g.onActivity(id, user, v.Path, j.state.Offset, total)
		}
		setProgress(w, j.state)
		return code
	case "finish":
		size, ok := parseNumber(r, "Size")
		if !ok || size != v.Offset || v.Total >= 0 && size != v.Total {
			return 409
		}
		if g.onActivity != nil {
			g.onActivity(id, user, v.Path, -1, 0)
		}
		if v.Done {
			return 204
		}
		if j.busy {
			return 202
		}
		if j.failure != 0 {
			code := j.failure
			j.failure = 0
			return code
		}
		if !v.Publishing {
			if code := g.allowed(user, v.Path, max(0, size-v.OldSize), true); code != 200 {
				return code
			}
		}
		select {
		case s.queue <- struct{}{}:
			j.busy = true
			go g.publish(j, v, auth)
			return 202
		default:
			return 429
		}
	}
	return 404
}

// Only committed prefixes are readable. The prior receipt remains authoritative
// until both the payload and the new receipt have been synchronized to disk.
func (g *gateway) appendChunk(r *http.Request, j *job, off, n int64, reuse bool) int {
	s := g.store
	select {
	case s.writers <- struct{}{}:
		defer func() { <-s.writers }()
	default:
		return 429
	}
	v := j.state
	body := io.Reader(r.Body)
	var checksum hash.Hash
	var expected []byte
	if values := r.Header.Values("X-Space-Chunk-SHA256"); len(values) != 0 {
		if len(values) != 1 || len(values[0]) != base64.StdEncoding.EncodedLen(sha256.Size) {
			return 400
		}
		var err error
		expected, err = base64.StdEncoding.Strict().DecodeString(values[0])
		if err != nil || len(expected) != sha256.Size {
			return 400
		}
		checksum = sha256.New()
	}
	f, err := os.OpenFile(s.file(v.ID, ".part"), os.O_RDWR, 0600)
	if err != nil {
		return 500
	}
	defer f.Close()
	if reuse {
		if off < v.Offset {
			if _, err := io.CopyN(checksum, io.NewSectionReader(f, off, n), n); err != nil {
				return 500
			}
			if !bytes.Equal(checksum.Sum(nil), expected) {
				return 409
			}
			return 200
		}
		ctx, cancel := context.WithTimeout(r.Context(), 30*time.Second)
		defer cancel()
		src, code := g.deltaSource(ctx, r.Header.Get("Authorization"), v, f, off, n, expected)
		if code != 200 {
			return code
		}
		defer src.Close()
		body = src
	}
	if checksum != nil {
		body = io.TeeReader(body, checksum)
	}
	if off < v.Offset {
		// A repeated POST is acknowledged only if it matches all prior bytes.
		disk, wire := make([]byte, 64<<10), make([]byte, 64<<10)
		for n > 0 {
			k := min(int64(len(disk)), n)
			if _, err = f.ReadAt(disk[:k], off); err != nil {
				return 500
			}
			if _, err = io.ReadFull(body, wire[:k]); err != nil {
				return 400
			}
			if !bytes.Equal(disk[:k], wire[:k]) {
				return 409
			}
			off += k
			n -= k
		}
		if checksum != nil && !bytes.Equal(checksum.Sum(nil), expected) {
			return 422
		}
		return 200
	}
	pending, claimed := s.claim(v, n)
	if !claimed {
		return 507
	}
	committed := false
	defer func(before receipt) { s.settle(before, n, committed) }(v)
	if code := g.allowed(v.User, v.Path, pending, true); code != 200 {
		return code
	}
	// A prior write might have reached disk before its receipt failed. Sparse
	// skips must never expose that uncommitted tail.
	if f.Truncate(off) != nil {
		return 507
	}
	if _, err = f.Seek(off, io.SeekStart); err != nil {
		return 500
	}
	if _, err = io.CopyN(sparsePart{f}, body, n); err != nil {
		_ = f.Truncate(off)
		if _, ok := err.(*os.PathError); ok {
			return 507
		}
		if reuse {
			return 204
		}
		return 400
	}
	if checksum != nil && !bytes.Equal(checksum.Sum(nil), expected) {
		_ = f.Truncate(off)
		if reuse {
			return 204
		}
		return 422
	}
	if f.Truncate(off+n) != nil || f.Sync() != nil {
		_ = f.Truncate(off)
		return 507
	}
	v.Offset += n
	v.Updated = time.Now().Unix()
	if err = s.persist(v); err != nil {
		return 507
	}
	j.state = v
	committed = true
	if checksum != nil {
		s.rememberBlock(v.ID, expected, off)
	}
	return 200
}
