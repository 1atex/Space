package main

import (
	"context"
	"io"
	"net/http"
	"path"
	"strings"
	"time"
)

// A workspace publication is a new copy. Keep the original in the sender's
// private folder and expose the new name only after the entire file arrived.
func readyPair(a accountInfo, from, to string) bool {
	if !a.Owner || !validPath(from, true) || !validPath(to, true) || strings.Count(to, "/") != 2 {
		return false
	}
	for _, p := range []string{from, to} {
		for _, part := range strings.Split(p[1:], "/") {
			if strings.HasPrefix(strings.ToLower(part), ".space-") && strings.HasSuffix(strings.ToLower(part), ".part") {
				return false
			}
		}
	}
	leaf := path.Base(to)
	if memberDevice.MatchString(leaf) || strings.ContainsAny(leaf, ":*?\"<>|") || strings.TrimRight(leaf, " .") != leaf {
		return false
	}
	src, _, _ := strings.Cut(from[1:], "/")
	dst, _, _ := strings.Cut(to[1:], "/")
	var source, target string
	for _, f := range a.Folders {
		if f.Role != "write" {
			continue
		}
		if f.Name == src && (f.Kind == "inbox" || f.Kind == "personal") {
			source = f.WorkspaceID
		}
		if f.Name == dst && f.Kind == "ready" {
			target = f.WorkspaceID
		}
	}
	return source != "" && source == target
}

func workspacePublish(w http.ResponseWriter, r *http.Request, c credentials, d map[string]any) error {
	if err := authenticate(r, c); err != nil {
		return err
	}
	a, err := rights(c.u)
	from, to := field(d, "path"), field(d, "to")
	if err != nil || !readyPair(a, from, to) {
		return denied
	}
	if limited("workspace-publish:"+c.u, 120) {
		return slow
	}
	err = browserChange(r, c, "COPY", from, to, 0, func() error {
		item, err := findFiles(r, c, from, true)
		if err != nil {
			return err
		}
		if item[0].Dir {
			return problem{400, "Выберите отдельный файл."}
		}
		if _, err = findFiles(r, c, to, true); err == nil {
			return upstreamError(412)
		} else if !missing(err) {
			return err
		}
		if status := checkPolicy(c.u, to, item[0].Size, true); status != 200 {
			return upstreamError(status)
		}
		// DAV COPY can leave a partial destination. Stage under an unguessable
		// sibling and commit with Overwrite: F even if the name was free above.
		tmp := path.Join(path.Dir(to), ".space-"+token()+".part")
		src, err := davRequest(r, c, "GET", from, nil, nil)
		if err != nil {
			return err
		}
		defer src.Body.Close()
		if src.ContentLength != item[0].Size {
			return upstreamError(409)
		}
		req := r.Clone(r.Context())
		req.ContentLength = src.ContentLength
		res, err := davRequest(req, c, "PUT", tmp, io.LimitReader(src.Body, src.ContentLength), map[string]string{"If-None-Match": "*", "Content-Type": "application/octet-stream"})
		if err == nil {
			res.Body.Close()
			err = mutate(r, c, "MOVE", tmp, to)
		}
		if err != nil {
			ctx, cancel := context.WithTimeout(context.WithoutCancel(r.Context()), 15*time.Second)
			defer cancel()
			_ = mutate(r.WithContext(ctx), c, "DELETE", tmp, "")
		}
		return err
	})
	if err != nil {
		return err
	}
	changed()
	respond(w, 200, map[string]any{"ok": true, "path": to})
	return nil
}
