package main

import (
	"context"
	"io"
	"net/http"
	"net/url"
	"path"
	"strconv"
	"strings"
	"time"
)

// Basic credentials are for the existing native client. Browser links use
// the portal's short lived cookie and its normal origin/X-Space protections.
func quickAPI(w http.ResponseWriter, r *http.Request, op string, d map[string]any) error {
	if quick == nil {
		return problem{503, "Сервис ссылок временно недоступен."}
	}
	methods := map[string]string{"quick-link": "POST", "quick-revoke": "POST", "quick-links": "GET", "quick-status": "POST", "quick-download": "GET"}
	if methods[op] != r.Method {
		return bad
	}
	if limited("quick:"+clientIP(r), 1800) {
		return slow
	}
	authMu.Lock()
	c, ok := sessions[sid(r)]
	authMu.Unlock()
	if u, p, present := r.BasicAuth(); present {
		if len(r.Header.Values("Authorization")) != 1 || limited("quick-auth:"+clientIP(r), 180) {
			return slow
		}
		c = credentials{u: u, p: p}
	} else if !ok || time.Now().After(c.until) {
		return unauth
	}
	if e := authenticate(r, c); e != nil {
		return e
	}
	var out any
	var e error
	switch op {
	case "quick-status":
		out, e = quick.status(r, c, field(d, "id"))
	case "quick-download":
		return quick.download(w, r, c, r.URL.Query().Get("id"))
	case "quick-link":
		if limited("quick-create:"+c.u, 90) {
			return slow
		}
		out, e = quick.create(r, c, d)
	case "quick-links", "quick-revoke":
		a, err := rights(c.u)
		if err != nil {
			return denied
		}
		if op == "quick-links" {
			out, e = quick.list(c.u, a)
		} else {
			e = quick.revoke(c.u, field(d, "id"), a.Owner)
			out = map[string]bool{"ok": true}
		}
	}
	if e != nil {
		return e
	}
	respond(w, 200, out)
	return nil
}

func (q *quickStore) create(r *http.Request, c credentials, d map[string]any) (any, error) {
	p, id := field(d, "path"), field(d, "session")
	if !validPath(p, true) || strings.HasPrefix(path.Base(p), ".space-") && strings.HasSuffix(p, ".part") {
		return nil, bad
	}
	if v, ok := d["public"]; ok && v != false {
		return nil, bad
	}
	if v, ok := d["password"]; ok && v != "" {
		return nil, bad
	}
	if v, ok := d["session"]; ok && (v != id || id != "" && !quickSession.MatchString(id)) {
		return nil, bad
	}
	days := float64(7)
	if v, ok := d["days"]; ok {
		days, _ = v.(float64)
	}
	size, _ := d["size"].(float64)
	if days < 1 || days > 30 || days != float64(int(days)) || size < 0 || size > 1<<40 || size != float64(int64(size)) {
		return nil, bad
	}
	if checkPolicy(c.u, p, 0, id != "") != 200 {
		return nil, denied
	}
	l := quickLink{id: token(), user: c.u, p: p, session: id, size: int64(size), expires: time.Now().Add(time.Duration(days) * 24 * time.Hour).UnixMilli()}
	if id != "" {
		before := q.source.Progress(c.u, p, id)
		if before.Mismatch {
			return nil, denied
		}
		if !before.Done && before.ETag == "" {
			// A large overwriting PUT can own the write lock for minutes.
			// A waiting link grants no access to the existing file. Register it
			// without the lock, then handle a concurrent finish or cancellation.
			if before.Total > 0 {
				l.size = before.Total
			}
			if e := q.save(l); e != nil {
				return nil, e
			}
			after := q.source.Progress(c.u, p, id)
			if !after.Mismatch && !(before.Found && !after.Found) && !after.Done && after.ETag == "" {
				return l.item(), nil
			}
			// The receipt changed before we could return a link. Discard that
			// unissued ID and use the fully verified completed-receipt path.
			if e := q.revoke(c.u, l.id, false); e != nil {
				return nil, e
			}
			if after.Mismatch || !after.Found {
				return nil, quickGone
			}
			l.id = token()
		}
	}
	unlock, e := historyReadLock(r.Context(), p)
	if e != nil {
		return nil, e
	}
	defer unlock()
	if id != "" {
		progress := q.source.Progress(c.u, p, id)
		if progress.Mismatch {
			return nil, denied
		}
		if !strongTag(progress.ETag) {
			return nil, quickGone
		}
		l.session, l.tag, l.size = "", progress.ETag, progress.Offset
	}
	if l.session == "" {
		files, e := findFiles(r, c, p, true)
		if e != nil {
			return nil, e
		}
		if files[0].Dir {
			return nil, problem{400, "Выберите файл для отправки ссылки."}
		}
		current, n, e := quickHead(r, c, p)
		if e != nil {
			return nil, e
		}
		if l.tag != "" && (current != l.tag || n != l.size) {
			return nil, quickGone
		}
		l.tag, l.size = current, n
	}
	if e = q.save(l); e != nil {
		return nil, e
	}
	return l.item(), nil
}
func quickHead(r *http.Request, c credentials, p string) (string, int64, error) {
	ctx, cancel := context.WithTimeout(r.Context(), 15*time.Second)
	defer cancel()
	res, e := davRequest(r.WithContext(ctx), c, "HEAD", p, nil, nil)
	if e != nil {
		return "", 0, e
	}
	defer res.Body.Close()
	tag := res.Header.Get("ETag")
	if !strongTag(tag) || res.ContentLength < 0 {
		return "", 0, quickGone
	}
	return tag, res.ContentLength, nil
}

func (q *quickStore) allowed(c credentials, id string) (quickLink, error) {
	l, e := q.get(id)
	if e != nil {
		return l, e
	}
	if !validPath(l.p, true) || checkPolicy(c.u, l.p, 0, false) != 200 || checkPolicy(l.user, l.p, 0, l.session != "") != 200 {
		return l, denied
	}
	return l, nil
}
func (q *quickStore) status(r *http.Request, c credentials, id string) (any, error) {
	l, e := q.allowed(c, id)
	if e != nil {
		return nil, e
	}
	offset, total := l.size, l.size
	publishing := false
	if l.session != "" {
		progress := q.source.Progress(l.user, l.p, l.session)
		if progress.Mismatch {
			return nil, quickGone
		}
		if progress.Done {
			l, e = q.allowed(c, id)
			if e != nil {
				return nil, e
			}
			if l.session != "" {
				return nil, quickGone
			}
			offset, total = l.size, l.size
		} else {
			offset = progress.Offset
			if progress.Total > 0 {
				total = progress.Total
			}
			if offset > total {
				total = 0
			}
			publishing = progress.Publishing
		}
	}
	if l.session == "" {
		tag, n, e := quickHead(r, c, l.p)
		if e != nil {
			return nil, e
		}
		if tag != l.tag || n != l.size {
			return nil, quickGone
		}
	}
	return map[string]any{"name": path.Base(l.p), "creator": l.user, "expiresAt": l.expires, "size": total, "offset": offset, "publishing": publishing, "ready": l.session == ""}, nil
}

func (q *quickStore) download(w http.ResponseWriter, r *http.Request, c credentials, id string) error {
	l, e := q.allowed(c, id)
	if e != nil {
		return e
	}
	if l.session != "" {
		return problem{409, "Файл ещё загружается."}
	}
	res, e := q.openDownload(r, c, l)
	if e != nil {
		return e
	}
	defer res.Body.Close()
	h := w.Header()
	h.Set("Content-Type", "application/octet-stream")
	h.Set("Content-Disposition", "attachment; filename*=UTF-8''"+strings.ReplaceAll(url.QueryEscape(path.Base(l.p)), "+", "%20"))
	h.Set("Content-Security-Policy", "default-src 'none'; sandbox")
	h.Set("Cross-Origin-Resource-Policy", "same-origin")
	h.Set("Content-Length", strconv.FormatInt(res.ContentLength, 10))
	h.Set("ETag", l.tag)
	h.Set("Accept-Ranges", "bytes")
	if res.StatusCode == 206 {
		h.Set("Content-Range", res.Header.Get("Content-Range"))
	}
	w.WriteHeader(res.StatusCode)
	if _, e = io.CopyN(w, res.Body, res.ContentLength); e != nil {
		panic(http.ErrAbortHandler)
	}
	if res.StatusCode == 200 && c.u != l.user {
		inboxNote(l.user, "Файл скачан по ссылке", c.u+" · "+path.Base(l.p))
	}
	return nil
}

// Lock only until DAV has opened the exact version, not for the entire transfer.
func (q *quickStore) openDownload(r *http.Request, c credentials, l quickLink) (*http.Response, error) {
	unlock, e := historyReadLock(r.Context(), l.p)
	if e != nil {
		return nil, e
	}
	defer unlock()
	now, e := q.allowed(c, l.id)
	if e != nil {
		return nil, e
	}
	if now != l || !strongTag(l.tag) {
		return nil, quickGone
	}
	req, e := http.NewRequestWithContext(r.Context(), "GET", davURL(l.p), nil)
	if e != nil {
		return nil, e
	}
	req.SetBasicAuth(c.u, c.p)
	req.Header.Set("X-Real-IP", clientIP(r))
	req.Header.Set("Accept-Encoding", "identity")
	req.Header.Set("If-Match", l.tag)
	partial := r.Header.Get("Range")
	if partial != "" {
		if !strings.HasPrefix(partial, "bytes=") || strings.Contains(partial, ",") || len(partial) > 64 {
			return nil, bad
		}
		req.Header.Set("Range", partial)
	}
	res, e := httpClient.Do(req)
	if e != nil {
		return nil, e
	}
	valid := res.StatusCode == 200 && res.ContentLength == l.size ||
		res.StatusCode == 206 && partial != "" && res.ContentLength >= 0 && res.ContentLength <= l.size && strings.HasSuffix(res.Header.Get("Content-Range"), "/"+strconv.FormatInt(l.size, 10))
	if !valid || res.Header.Get("ETag") != l.tag {
		res.Body.Close()
		if res.StatusCode == 416 {
			return nil, problem{416, "Недопустимый диапазон файла."}
		}
		return nil, quickGone
	}
	if _, e = q.allowed(c, l.id); e != nil {
		res.Body.Close()
		return nil, e
	}
	return res, nil
}
