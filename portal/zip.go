package main

import (
	"archive/zip"
	"io"
	"net/http"
	"net/url"
	"path"
	"strings"
	"time"
)

// Stream stored entries directly from the user's DAV session. A failed
// download must never have a valid central directory for a partial selection.
func downloadZip(w http.ResponseWriter, r *http.Request, c credentials, dir string) error {
	names := r.URL.Query()["name"]
	if dir == "/" || len(names) == 0 || len(names) > 10000 {
		return bad
	}
	seen := make(map[string]bool, len(names))
	for _, name := range names {
		if name == "" || strings.ContainsAny(name, "/:\\") || !validPath(dir+"/"+name, true) || seen[name] {
			return bad
		}
		seen[name] = true
	}
	list, err := davItems(r, c, dir, false, true)
	if err != nil {
		return err
	}
	var files []fileItem
	for _, f := range list {
		if seen[f.Name] {
			files = append(files, f)
		}
	}
	if len(files) != len(names) {
		return upstreamError(404)
	}
	filename := path.Base(dir)
	if len(files) == 1 {
		filename = files[0].Name
	}
	w.Header().Set("Content-Type", "application/zip")
	w.Header().Set("Content-Disposition", "attachment; filename*=UTF-8''"+url.PathEscape(filename+".zip"))
	w.Header().Set("Cache-Control", "private, no-store")
	z := zip.NewWriter(w)
	buf := make([]byte, 64<<10)
	budget := 100000
	var walk func(string, []fileItem, int) error
	walk = func(prefix string, entries []fileItem, depth int) error {
		budget -= len(entries)
		if budget < 0 || depth > 128 {
			return bad
		}
		for _, f := range entries {
			name := prefix + f.Name
			p := dir + "/" + name
			if strings.ContainsAny(f.Name, "/:\\") || !validPath(p, true) {
				return bad
			}
			h := zip.FileHeader{Name: name, Method: zip.Store}
			if f.Modified > 0 {
				h.Modified = time.UnixMilli(f.Modified).UTC()
			}
			if f.Dir {
				h.Name += "/"
			}
			out, e := z.CreateHeader(&h)
			if e != nil {
				return e
			}
			if f.Dir {
				children, e := davItems(r, c, p, false, true)
				if e != nil {
					return e
				}
				if e = walk(h.Name, children, depth+1); e != nil {
					return e
				}
				continue
			}
			res, e := davRequest(r, c, "GET", p, nil, nil)
			if e != nil {
				return e
			}
			n, e := io.CopyBuffer(out, res.Body, buf)
			res.Body.Close()
			if e != nil {
				return e
			}
			if n != f.Size {
				return io.ErrUnexpectedEOF
			}
		}
		return nil
	}
	if walk("", files, 0) != nil || z.Close() != nil {
		panic(http.ErrAbortHandler)
	}
	return nil
}
