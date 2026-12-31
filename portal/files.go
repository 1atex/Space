package main

import (
	"bytes"
	"context"
	"encoding/json"
	"encoding/xml"
	"io"
	"net/http"
	"net/url"
	"path"
	"regexp"
	"sort"
	"strconv"
	"strings"
	"time"
	"unicode"
	"unicode/utf8"
)

var fileErrors = map[int]string{400: "Проверьте имя и параметры.", 401: "Войдите заново.", 403: "Нет доступа к этой операции.", 404: "Файл, папка или ссылка не найдены.", 405: "Операция недоступна или это имя уже занято.", 409: "Папка не найдена или имя уже занято.", 412: "Такое имя уже существует.", 413: "Размер файла превышает ограничение.", 423: "Файл занят.", 429: slow.msg, 507: "В папке недостаточно места."}

func upstreamError(code int) error {
	if s := fileErrors[code]; s != "" {
		return problem{code, s}
	}
	return problem{502, "Хранилище не выполнило операцию."}
}
func validPath(p string, mutate bool) bool {
	if len(p) == 0 || p[0] != '/' || len(p) > 4096 || path.Clean(p) != p || strings.Contains(p, "\\") || strings.IndexFunc(p, unicode.IsControl) >= 0 || !utf8.ValidString(p) {
		return false
	}
	if mutate && strings.Count(p, "/") < 2 {
		return false
	}
	for _, s := range strings.Split(p, "/") {
		if len(s) > 255 {
			return false
		}
	}
	return true
}
func davURL(p string) string { return davOrigin + (&url.URL{Path: p}).EscapedPath() }
func davRequest(r *http.Request, c credentials, op, p string, body io.Reader, headers map[string]string) (*http.Response, error) {
	q, e := http.NewRequestWithContext(r.Context(), op, davURL(p), body)
	if e != nil {
		return nil, e
	}
	q.SetBasicAuth(c.u, c.p)
	q.Header.Set("X-Real-IP", clientIP(r))
	q.Header.Set("Accept-Encoding", "identity")
	if op == "PUT" {
		q.ContentLength = r.ContentLength
		if q.ContentLength == 0 {
			q.Body = http.NoBody
		}
	}
	for k, v := range headers {
		q.Header.Set(k, v)
	}
	res, e := httpClient.Do(q)
	if e != nil {
		return nil, e
	}
	status := res.StatusCode
	valid := status == 200 || status == 201 || status == 204
	if op == "PROPFIND" {
		valid = status == 207
	}
	if op == "GET" {
		valid = status == 200
	}
	if !valid {
		res.Body.Close()
		return nil, upstreamError(res.StatusCode)
	}
	return res, nil
}

type fileItem struct {
	Name     string `json:"name"`
	Dir      bool   `json:"dir"`
	Size     int64  `json:"size"`
	Modified int64  `json:"modified"`
}

func findFiles(r *http.Request, c credentials, p string, one bool) ([]fileItem, error) {
	return davItems(r, c, p, one, false)
}
func davItems(r *http.Request, c credentials, p string, one, strict bool) ([]fileItem, error) {
	return readDAVItems(r, c, p, one, strict, nil)
}

// Batch verification consumes version tags as they arrive, without retaining or
// sorting an entire second copy of the directory.
func readDAVItems(r *http.Request, c credentials, p string, one, strict bool, visit func(string, fileItem, string)) ([]fileItem, error) {
	depth := "1"
	if one {
		depth = "0"
	}
	prop := "<D:propfind xmlns:D=\"DAV:\"><D:prop><D:resourcetype/><D:getcontentlength/><D:getlastmodified/></D:prop></D:propfind>"
	if visit != nil {
		prop = `<D:propfind xmlns:D="DAV:"><D:prop><D:resourcetype/><D:getcontentlength/><D:getetag/></D:prop></D:propfind>`
	}
	res, e := davRequest(r, c, "PROPFIND", p, strings.NewReader(prop), map[string]string{"Depth": depth, "Content-Type": "application/xml; charset=utf-8"})
	if e != nil {
		return nil, e
	}
	defer res.Body.Close()
	dec := xml.NewDecoder(io.LimitReader(res.Body, 32<<20))
	entries := []fileItem{}
	root := false
	self := false
	seen := map[string]bool{}
	for {
		tok, e := dec.Token()
		if e == io.EOF {
			break
		}
		if e != nil {
			return nil, e
		}
		node, ok := tok.(xml.StartElement)
		if !ok {
			continue
		}
		if node.Name.Local == "multistatus" {
			root = true
		}
		if node.Name.Local != "response" {
			continue
		}
		var entry struct {
			Href  string `xml:"href"`
			Props []struct {
				Status   string    `xml:"status"`
				Folder   *struct{} `xml:"prop>resourcetype>collection"`
				Size     string    `xml:"prop>getcontentlength"`
				Modified string    `xml:"prop>getlastmodified"`
				ETag     string    `xml:"prop>getetag"`
			} `xml:"propstat"`
		}
		if e = dec.DecodeElement(&entry, &node); e != nil {
			return nil, e
		}
		u, e := url.Parse(entry.Href)
		if e != nil {
			if strict {
				return nil, bad
			}
			continue
		}
		fp := strings.TrimSuffix(u.Path, "/")
		if fp == "" {
			fp = "/"
		}
		if strict {
			if !validPath(fp, false) || seen[fp] || one && fp != p || !one && fp != p && path.Dir(fp) != p {
				return nil, bad
			}
			if fp == p {
				self = true
			}
		}
		if !validPath(fp, false) || one && fp != p || !one && (fp == p || path.Dir(fp) != p) {
			continue
		}
		for _, s := range entry.Props {
			if !strings.Contains(s.Status, " 200") {
				continue
			}
			f := fileItem{Name: path.Base(fp), Dir: s.Folder != nil}
			f.Size, e = strconv.ParseInt(s.Size, 10, 64)
			if strict && !f.Dir && (e != nil || f.Size < 0) {
				return nil, bad
			}
			if strict {
				seen[fp] = true
			}
			if visit != nil {
				visit(fp, f, s.ETag)
				break
			}
			if tm, e := http.ParseTime(s.Modified); e == nil {
				f.Modified = tm.UnixMilli()
			}
			entries = append(entries, f)
			break
		}
		if strict && !seen[fp] {
			return nil, upstreamError(502)
		}
	}
	if strict && !self {
		return nil, upstreamError(502)
	}
	if !root || one && visit == nil && len(entries) != 1 {
		return nil, upstreamError(502)
	}
	sort.Slice(entries, func(i, j int) bool {
		a, b := entries[i], entries[j]
		if a.Dir != b.Dir {
			return a.Dir
		}
		return strings.ToLower(a.Name) < strings.ToLower(b.Name)
	})
	return entries, nil
}
func mutate(r *http.Request, c credentials, op, p, to string) error {
	h := map[string]string{}
	if to != "" {
		h["Destination"] = davURL(to)
		h["Overwrite"] = "F"
	}
	resp, e := davRequest(r, c, op, p, nil, h)
	if e == nil {
		resp.Body.Close()
	}
	return e
}
func files(w http.ResponseWriter, r *http.Request, op string, c credentials, d map[string]any) error {
	return fileOperations(w, r, op, c, d, browserChange)
}

type changeWriter func(*http.Request, credentials, string, string, string, int64, func() error) error

func fileOperations(w http.ResponseWriter, r *http.Request, op string, c credentials, d map[string]any, write changeWriter) error {
	methods := map[string]string{"files": "GET", "zip": "GET", "download": "GET", "preview": "GET", "shares": "GET", "mkdir": "POST", "copy": "POST", "move": "POST", "delete": "POST", "upload": "PUT", "share": "POST", "unshare": "POST"}
	if methods[op] != r.Method {
		return problem{404, "Не найдено."}
	}
	if op == "shares" || op == "share" || op == "unshare" {
		a, e := rights(c.u)
		if e != nil || !a.Owner {
			return denied
		}
		value, e := shares(r, c, op, d)
		if e != nil {
			return e
		}
		respond(w, 200, value)
		return nil
	}
	p := field(d, "path")
	if r.Method != "POST" {
		p = r.URL.Query().Get("path")
		if op == "files" && p == "" {
			p = "/"
		}
	}
	if !validPath(p, r.Method != "GET") {
		return bad
	}
	switch op {
	case "files":
		items, e := findFiles(r, c, p, false)
		if e != nil {
			return e
		}
		respond(w, 200, map[string]any{"items": items})
		return nil
	case "zip":
		return downloadZip(w, r, c, p)
	case "download", "preview":
		if p == "/" {
			return bad
		}
		res, e := davRequest(r, c, "GET", p, nil, nil)
		if e != nil {
			return e
		}
		defer res.Body.Close()
		buf := make([]byte, 16)
		n, e := io.ReadFull(res.Body, buf)
		if e != nil && e != io.EOF && e != io.ErrUnexpectedEOF {
			return e
		}
		typ := "application/octet-stream"
		disp := "attachment"
		if op == "preview" {
			typ = http.DetectContentType(buf[:n])
			switch typ {
			case "image/jpeg", "image/gif", "image/png", "image/webp":
			default:
				return bad
			}
			disp = "inline"
		}
		w.Header().Set("Content-Type", typ)
		w.Header().Set("Content-Security-Policy", "default-src 'none'; sandbox")
		w.Header().Set("Content-Disposition", disp+"; filename*=UTF-8''"+strings.ReplaceAll(url.QueryEscape(path.Base(p)), "+", "%20"))
		w.Header().Set("Cross-Origin-Resource-Policy", "same-origin")
		if res.ContentLength >= 0 {
			w.Header().Set("Content-Length", strconv.FormatInt(res.ContentLength, 10))
		}
		w.Write(buf[:n])
		if _, e = io.Copy(w, res.Body); e != nil {
			panic(http.ErrAbortHandler)
		}
		return nil
	case "upload":
		if r.ContentLength < 0 || r.ContentLength > 1<<40 {
			return bad
		}
		if _, e := findFiles(r, c, p, true); e == nil {
			return upstreamError(412)
		} else if x, ok := e.(problem); !ok || x.code != 404 {
			return e
		}
		tmp := path.Join(path.Dir(p), ".space-"+token()+".part")
		resp, e := davRequest(r, c, "PUT", tmp, r.Body, map[string]string{"If-None-Match": "*", "Content-Type": "application/octet-stream"})
		if e != nil {
			return e
		}
		resp.Body.Close()
		if e = write(r, c, "PUT", p, "", r.ContentLength, func() error { return mutate(r, c, "MOVE", tmp, p) }); e != nil {
			ctx, stop := context.WithTimeout(context.WithoutCancel(r.Context()), 15*time.Second)
			defer stop()
			mutate(r.WithContext(ctx), c, "DELETE", tmp, "")
			return e
		}
	default:
		to := ""
		if op == "move" || op == "copy" {
			to = field(d, "to")
			if !validPath(to, true) || p == to || strings.HasPrefix(to, p+"/") {
				return bad
			}
		}
		method := map[string]string{"mkdir": "MKCOL", "copy": "COPY", "move": "MOVE", "delete": "DELETE"}[op]
		if e := write(r, c, method, p, to, 0, func() error { return mutate(r, c, method, p, to) }); e != nil {
			return e
		}
	}
	changed()
	respond(w, 200, map[string]bool{"ok": true})
	return nil
}

var shareID = regexp.MustCompile("^[A-Za-z0-9_-]{1,128}$")

func shares(r *http.Request, c credentials, op string, d map[string]any) (any, error) {
	ctx, cancel := context.WithTimeout(r.Context(), 30*time.Second)
	defer cancel()
	bearer := ""
	call := func(method, route string, in, out any) (string, error) {
		var body io.Reader
		if in != nil {
			b, e := json.Marshal(in)
			if e != nil {
				return "", e
			}
			body = bytes.NewReader(b)
		}
		q, e := http.NewRequestWithContext(ctx, method, apiOrigin+route, body)
		if e != nil {
			return "", e
		}
		q.Header.Set("Content-Type", "application/json")
		if bearer == "" {
			q.SetBasicAuth(c.u, c.p)
		} else {
			q.Header.Set("Authorization", "Bearer "+bearer)
		}
		res, e := httpClient.Do(q)
		if e != nil {
			return "", e
		}
		defer res.Body.Close()
		if res.StatusCode >= 300 {
			return "", upstreamError(res.StatusCode)
		}
		id := res.Header.Get("X-Object-ID")
		if loc := res.Header.Get("Location"); id == "" && loc != "" {
			id = path.Base(loc)
		}
		if out != nil {
			e = json.NewDecoder(io.LimitReader(res.Body, 4<<20)).Decode(out)
		}
		return id, e
	}
	var auth struct {
		Token string `json:"access_token"`
	}
	if _, e := call("GET", "/user/token", nil, &auth); e != nil {
		return nil, e
	}
	if auth.Token == "" {
		return nil, denied
	}
	bearer = auth.Token
	defer call("GET", "/user/logout", nil, nil)
	type share struct {
		ID, Name, Description string
		Paths                 []string
		Scope                 int
		Expires               int64 `json:"expires_at"`
		Used                  int64 `json:"used_tokens"`
	}
	item := func(s share) map[string]any {
		p := ""
		if len(s.Paths) > 0 {
			p = s.Paths[0]
		}
		dir := s.Description == "Space:folder"
		if len(s.Paths) == 1 && !dir && s.Description != "Space:file" && validPath(p, false) {
			if f, e := findFiles(r, c, p, true); e == nil {
				dir = f[0].Dir
			}
		}
		suffix := "?compress=false"
		if dir {
			suffix = "/browse"
		}
		return map[string]any{"id": s.ID, "path": p, "name": s.Name, "expiresAt": s.Expires, "used": s.Used, "url": "/web/client/pubshares/" + s.ID + suffix}
	}
	switch op {
	case "share":
		p := field(d, "path")
		days, _ := d["days"].(float64)
		pwd := field(d, "password")
		if !validPath(p, false) || p == "/" || days < 1 || days > 30 || days != float64(int(days)) || len(pwd) > 72 {
			return nil, bad
		}
		if v, ok := d["password"]; ok && v != pwd {
			return nil, bad
		}
		f, e := findFiles(r, c, p, true)
		if e != nil {
			return nil, e
		}
		s := share{Name: f[0].Name, Description: "Space:file", Paths: []string{p}, Expires: time.Now().Add(time.Duration(days) * 24 * time.Hour).UnixMilli()}
		if f[0].Dir {
			s.Description = "Space:folder"
		}
		req := map[string]any{"name": s.Name, "paths": s.Paths, "description": s.Description, "expires_at": s.Expires, "scope": 1}
		if pwd != "" {
			req["password"] = pwd
		}
		id, e := call("POST", "/user/shares", req, nil)
		if e != nil {
			return nil, e
		}
		if !shareID.MatchString(id) {
			return nil, upstreamError(502)
		}
		s.ID = id
		return item(s), nil
	case "unshare":
		id := field(d, "id")
		if !shareID.MatchString(id) {
			return nil, bad
		}
		_, e := call("DELETE", "/user/shares/"+id, nil, nil)
		return map[string]bool{"ok": true}, e
	}
	result := []any{}
	for offset := 0; ; offset += 500 {
		var list []share
		if _, e := call("GET", "/user/shares?limit=500&order=DESC&offset="+strconv.Itoa(offset), nil, &list); e != nil {
			return nil, e
		}
		for _, s := range list {
			if s.Scope == 1 && shareID.MatchString(s.ID) {
				result = append(result, item(s))
			}
		}
		if len(list) < 500 {
			break
		}
	}
	return map[string]any{"items": result}, nil
}
