package main

import (
	"archive/tar"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"fmt"
	"io"
	"net/http"
	"os"
	"path"
	"path/filepath"
	"strings"
	"time"
	"unicode/utf8"
)

// Serialize snapshots to private, random-named tar files in /spool/history.
// File and folder names from the drive are never interpreted as local paths.
type archiveWriter struct {
	j              *journal
	writer         io.Writer
	used, reserved int64
}

func (a *archiveWriter) Write(b []byte) (int, error) {
	if short := a.used + int64(len(b)) - a.reserved; short > 0 {
		j := a.j
		j.mu.Lock()
		used, e := j.usage()
		room := j.limit - used - j.reserved
		if e != nil || room < short || !enoughSpace(j.dir, short) {
			j.mu.Unlock()
			return 0, historyFull
		}
		reserve := min(room, max(short, 8<<20))
		j.reserved += reserve
		a.reserved += reserve
		j.mu.Unlock()
	}
	n, e := a.writer.Write(b)
	a.used += int64(n)
	return n, e
}
func (j *journal) archive(r *http.Request, c credentials, v *historyRow, p string, root fileItem) error {
	select {
	case j.workers <- struct{}{}:
		defer func() { <-j.workers }()
	default:
		return slow
	}
	name := token() + ".tar"
	filename := filepath.Join(j.dir, name)
	f, e := os.OpenFile(filename, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
	if e != nil {
		return historyFull
	}
	digest := sha256.New()
	stream := &archiveWriter{j: j, writer: io.MultiWriter(f, digest)}
	defer func() {
		f.Close()
		if v.archive == "" {
			os.Remove(filename)
		}
		j.mu.Lock()
		j.reserved -= stream.reserved - v.bytes
		j.mu.Unlock()
	}()
	tw := tar.NewWriter(stream)
	v.Size = 0
	v.Dir = root.Dir
	entries := 0
	buf := make([]byte, 128<<10)
	var save func(string, string, fileItem, int) error
	save = func(src, rel string, meta fileItem, depth int) error {
		entries++
		if depth > 256 || entries > 100000 || !validPath(src, true) {
			return problem{413, "Слишком много объектов для одной версии. Разделите операцию на части."}
		}
		if meta.Dir {
			if e := tw.WriteHeader(&tar.Header{Name: rel, Typeflag: tar.TypeDir, Mode: 0700}); e != nil {
				return e
			}
			list, e := davItems(r, c, src, false, true)
			if e != nil {
				return e
			}
			for _, item := range list {
				if e = save(src+"/"+item.Name, rel+"/"+item.Name, item, depth+1); e != nil {
					return e
				}
			}
			return nil
		}
		if meta.Size < 0 || meta.Size > j.limit-v.Size {
			return historyFull
		}
		if e := tw.WriteHeader(&tar.Header{Name: rel, Typeflag: tar.TypeReg, Mode: 0600, Size: meta.Size}); e != nil {
			return e
		}
		resp, e := davRequest(r, c, "GET", src, nil, nil)
		if e != nil {
			return e
		}
		defer resp.Body.Close()
		n, e := io.CopyBuffer(tw, resp.Body, buf)
		if e != nil {
			return e
		}
		if n != meta.Size {
			return upstreamError(502)
		}
		v.Size += n
		return nil
	}
	if e = save(p, "item", root, 0); e != nil {
		return e
	}
	if e = tw.Close(); e != nil {
		return e
	}
	if f.Sync() != nil || f.Close() != nil || syncArchiveDir(j.dir) != nil {
		return historyFull
	}
	v.archive = name
	v.bytes = stream.used
	v.digest = hex.EncodeToString(digest.Sum(nil))
	return nil
}

func missing(e error) bool { p, ok := e.(problem); return ok && p.code == 404 }
func restoreName(original string, dir bool, i int) string {
	if i == 0 {
		return original
	}
	base := path.Base(original)
	ext := ""
	if !dir {
		if suffix := path.Ext(base); len(suffix) < len(base) && len(suffix) < 60 {
			ext = suffix
			base = strings.TrimSuffix(base, suffix)
		}
	}
	suffix := " (восстановлено)"
	if i > 1 {
		suffix = fmt.Sprintf(" (восстановлено %d)", i)
	}
	for len(base)+len(suffix)+len(ext) > 255 {
		_, n := utf8.DecodeLastRuneInString(base)
		base = base[:len(base)-n]
	}
	return path.Join(path.Dir(original), base+suffix+ext)
}

// Never overwrite an existing file, even if it appeared after PROPFIND.
// The original version stays recoverable until the final MOVE succeeds.
func (j *journal) restore(r *http.Request, c credentials, v historyRow) (string, error) {
	select {
	case j.workers <- struct{}{}:
		defer func() { <-j.workers }()
	default:
		return "", slow
	}
	source := v.Path
	if v.To != "" {
		source = v.To
	} // overwriting MOVE/COPY saves the former destination
	if !validPath(source, true) {
		return "", bad
	}
	id, e := j.space(c.u, source)
	if e != nil || id != v.space {
		return "", denied
	}
	f, e := os.Open(filepath.Join(j.dir, v.archive))
	if e != nil {
		return "", e
	}
	defer f.Close()
	h := sha256.New()
	n, e := io.Copy(h, f)
	if e != nil || n != v.bytes || hex.EncodeToString(h.Sum(nil)) != v.digest {
		return "", problem{409, "Архив повреждён. Восстановление остановлено."}
	}
	if _, e = f.Seek(0, 0); e != nil {
		return "", e
	}

	parent := path.Dir(source)
	tmp := path.Join(parent, ".space-"+token()+".part")
	if !validPath(tmp, true) {
		return "", bad
	}
	// Reserve sibling names before writing the private staging tree. Subtree
	// locking also prevents a simultaneous deletion of its parent.
	release, e := lockPaths(r.Context(), false, tmp)
	if e != nil {
		return "", e
	}
	defer release()
	if _, e = findFiles(r, c, tmp, true); !missing(e) {
		return "", upstreamError(409)
	}
	staged := false
	defer func() {
		if staged {
			ctx, cancel := context.WithTimeout(context.WithoutCancel(r.Context()), 30*time.Second)
			defer cancel()
			mutate(r.WithContext(ctx), c, "DELETE", tmp, "")
		}
	}()
	reader := tar.NewReader(f)
	first := true
	for {
		header, e := reader.Next()
		if e == io.EOF {
			break
		}
		if e != nil {
			return "", e
		}
		if first && header.Name != "item" || !first && !strings.HasPrefix(header.Name, "item/") {
			return "", bad
		}
		dest := tmp + strings.TrimPrefix(header.Name, "item")
		if !validPath(dest, true) {
			return "", bad
		}
		switch header.Typeflag {
		case tar.TypeDir:
			if e = mutate(r, c, "MKCOL", dest, ""); e != nil {
				return "", e
			}
		case tar.TypeReg:
			req := r.Clone(r.Context())
			req.ContentLength = header.Size
			resp, e := davRequest(req, c, "PUT", dest, reader, map[string]string{"Content-Type": "application/octet-stream"})
			if e != nil {
				return "", e
			}
			resp.Body.Close()
		default:
			return "", bad
		}
		first = false
		staged = true
	}
	if first {
		return "", bad
	}

	for i := 0; i < 1000; i++ {
		dest := restoreName(source, v.Dir, i)
		if !validPath(dest, true) {
			return "", bad
		}
		unlock, e := lockPaths(r.Context(), false, dest)
		if e != nil {
			return "", e
		}
		if _, e = findFiles(r, c, dest, true); e == nil {
			unlock()
			continue
		} else if !missing(e) {
			unlock()
			return "", e
		}
		defer unlock()
		action := &historyRow{User: c.u, Action: "restore", Path: source, To: dest, space: id, Size: v.Size, Dir: v.Dir}
		if e = j.stage(action); e != nil {
			return "", e
		}
		e = mutate(r, c, "MOVE", tmp, dest)
		j.finish(action, e == nil, false)
		if e != nil {
			return "", e
		}
		staged = false
		signalQuick(c, dest, "")
		return dest, nil
	}
	return "", upstreamError(412)
}
