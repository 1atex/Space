package main

import (
	"context"
	"encoding/base64"
	"log"
	"net/http"
	"net/url"
	"path"
	"space/transfer"
	"strings"
)

func signalQuick(c credentials, p, session string) {
	if e := quickChanged(c.u, p, "", session); e != nil {
		log.Print("Space: quick link refresh unavailable")
	}
}

// All three writers (browser, WebDAV and resumable uploads) enter this
// boundary before publishing. Hold it through link invalidation and commit.
func beginChange(r *http.Request, c credentials, op, p, to string, overwrite bool, size int64, session string) (done func(int), err error) {
	j := historyJournal
	if j == nil {
		return nil, problem{503, "История изменений недоступна."}
	}
	if !validPath(p, true) || to != "" && (!validPath(to, true) || pathsOverlap(p, to)) {
		return nil, bad
	}
	v := &historyRow{User: c.u, Path: p, To: to, Size: max(0, size)}
	v.Action = map[string]string{"PUT": "create", "DELETE": "delete", "MKCOL": "mkdir", "MOVE": "move", "COPY": "copy"}[op]
	if v.Action == "" {
		return nil, bad
	}
	v.Dir = op == "MKCOL"
	affected := p
	paths := []string{p}
	if to != "" {
		paths = append(paths, to)
		affected = to
	}
	v.space, err = j.space(c.u, affected)
	if err != nil {
		return nil, err
	}
	if op == "MOVE" {
		if _, err = j.space(c.u, p); err != nil {
			return nil, err
		}
	}
	unlock, e := lockPaths(r.Context(), false, paths...)
	if e != nil {
		return nil, e
	}
	defer func() {
		if err != nil {
			unlock()
		}
	}()
	// Compare inside the same namespace lock as the history snapshot and
	// final PUT. A check at upload start alone would allow stale writers.
	base := transfer.MatchBase(r.Context())
	if op == "MOVE" && overwrite {
		base = r.Header.Get("X-Space-Base")
	}
	if base != "" {
		tag, _, e := quickHead(r, c, affected)
		if e != nil && !missing(e) && e != quickGone {
			return nil, e
		}
		if e != nil || base != base64.RawURLEncoding.EncodeToString([]byte(tag)) {
			return nil, problem{412, "Файл изменился после открытия."}
		}
	}
	if to != "" {
		info, e := davItems(r, c, p, true, true)
		if e != nil {
			return nil, e
		}
		v.Size = info[0].Size
		v.Dir = info[0].Dir
	}
	if op == "DELETE" || overwrite {
		info, e := davItems(r, c, affected, true, true)
		if e != nil && (op == "DELETE" || !missing(e)) {
			return nil, e
		}
		if e == nil {
			if op == "PUT" {
				v.Action = "replace"
				if info[0].Dir {
					return nil, upstreamError(409)
				}
			}
			if e = j.archive(r, c, v, affected, info[0]); e != nil {
				return nil, e
			}
		}
	}
	// Small create-only uploads PUT a private temporary name, then MOVE it
	// into place. Expose one user-visible creation rather than a hidden move.
	if op == "MOVE" && !overwrite && !v.Dir && liveHidden(p) && !liveHidden(to) && path.Dir(p) == path.Dir(to) {
		v.Path, v.To, v.Action = to, "", "create"
	}
	if e = j.stage(v); e != nil {
		j.unlink(v.archive)
		return nil, e
	}
	return func(status int) {
		defer unlock()
		ok := status == 200 || status == 201 || status == 204
		j.finish(v, ok, status == 0 || status == 207 || status >= 500)
		if ok {
			if op == "MOVE" {
				signalQuick(c, p, "")
			}
			signalQuick(c, affected, session)
		}
	}, nil
}

func beginPublish(ctx context.Context, user, p, auth, session string, overwrite bool, size int64) (func(bool), int) {
	r := (&http.Request{Header: make(http.Header)}).WithContext(ctx)
	r.Header.Set("Authorization", auth)
	name, pw, ok := r.BasicAuth()
	if !ok || name != user {
		return nil, 401
	}
	done, e := beginChange(r, credentials{u: name, p: pw}, "PUT", p, "", overwrite, size, session)
	if e != nil {
		if pe, ok := e.(problem); ok {
			return nil, pe.code
		}
		return nil, 503
	}
	return func(ok bool) {
		if ok {
			done(204)
		} else {
			done(0)
		}
	}, 200
}

type davResult struct {
	http.ResponseWriter
	code int
}

func (d *davResult) WriteHeader(code int) {
	if code >= 200 {
		d.code = code
	}
	d.ResponseWriter.WriteHeader(code)
}
func (d *davResult) Unwrap() http.ResponseWriter { return d.ResponseWriter }

func historyDAV(w http.ResponseWriter, r *http.Request, proxy http.Handler) {
	u, pwd, ok := r.BasicAuth()
	if !ok || !loginRE.MatchString(u) || len(r.Header.Values("Authorization")) != 1 || pwd == "" {
		w.Header().Set("WWW-Authenticate", `Basic realm="Space"`)
		fail(w, r, unauth)
		return
	}
	p := strings.TrimSuffix(r.URL.Path, "/")
	to := ""
	overwrite := r.Method == "PUT"
	if r.Method == "MOVE" || r.Method == "COPY" {
		dst, e := url.Parse(r.Header.Get("Destination"))
		if e != nil || len(r.Header.Values("Destination")) != 1 || dst.User != nil || dst.RawQuery != "" || dst.Fragment != "" || dst.Host != "" && !strings.EqualFold(dst.Host, domain) {
			fail(w, r, bad)
			return
		}
		to = strings.TrimSuffix(dst.Path, "/")
		if !validPath(to, true) {
			fail(w, r, bad)
			return
		}
		if len(r.Header.Values("Overwrite")) > 1 {
			fail(w, r, bad)
			return
		}
		overwrite = r.Header.Get("Overwrite") != "F"
		// Guarded MOVE is create-only on pre-0.10 servers. Upgrade it to
		// replacement here only after requiring an explicit base version.
		if r.Method == "MOVE" && r.Header.Get("X-Space-Replace") == "1" {
			if overwrite || len(r.Header.Values("X-Space-Base")) != 1 || r.Header.Get("X-Space-Base") == "" {
				fail(w, r, bad)
				return
			}
			overwrite = true
			r.Header.Set("Overwrite", "T")
		}
	}
	c := credentials{u: u, p: pwd}
	// A Basic header alone must not reveal the folder policy or hold a file lock.
	if e := authenticate(r, c); e != nil {
		fail(w, r, e)
		return
	}
	done, e := beginChange(r, c, r.Method, p, to, overwrite, r.ContentLength, "")
	if e != nil {
		fail(w, r, e)
		return
	}
	out := &davResult{ResponseWriter: w}
	defer func() {
		done(out.code)
		if out.code >= 200 && out.code < 300 {
			changed()
		}
	}()
	proxy.ServeHTTP(out, r)
}

// Wrapper used by the browser API for operations already validated by files.
func browserChange(r *http.Request, c credentials, method, p, to string, size int64, apply func() error) error {
	done, e := beginChange(r, c, method, p, to, false, size, "")
	if e != nil {
		return e
	}
	status := 0
	defer func() { done(status) }()
	if e = apply(); e == nil {
		status = 204
	} else if pe, ok := e.(problem); ok {
		status = pe.code
	}
	return e
}
