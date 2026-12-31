package main

import (
	"net/http"
	"slices"
	"sort"
	"strings"
	"time"
)

type fileVersion struct {
	ID      string `json:"id"`
	User    string `json:"username"`
	Action  string `json:"action"`
	At      int64  `json:"at"`
	Size    int64  `json:"size"`
	Expires int64  `json:"expiresAt"`
}

func (j *journal) versions(user, p string) ([]fileVersion, error) {
	space, e := j.space(user, p)
	if e != nil {
		return nil, e
	}
	rows, e := j.db.Query(`SELECT id,username,action,at,size,expires FROM events
 WHERE pending=0 AND archive!='' AND dir=0 AND space=? AND
 (CASE WHEN dest='' THEN path ELSE dest END)=? AND expires>? ORDER BY id DESC LIMIT 100`, space, p, time.Now().UnixMilli())
	if e != nil {
		return nil, e
	}
	defer rows.Close()
	list := []fileVersion{}
	for rows.Next() {
		var x fileVersion
		if e = rows.Scan(&x.ID, &x.User, &x.Action, &x.At, &x.Size, &x.Expires); e != nil {
			return nil, e
		}
		list = append(list, x)
	}
	return list, rows.Err()
}
func (j *journal) recoverFile(r *http.Request, c credentials, p, id string) (string, error) {
	space, e := j.space(c.u, p)
	if e != nil {
		return "", e
	}
	v, e := j.acquire(id)
	if e != nil {
		return "", e
	}
	defer j.release(v.ID)
	effective := v.To
	if effective == "" {
		effective = v.Path
	}
	if v.Dir || v.space != space || effective != p {
		return "", expiredVersion
	}
	// Restore as a new file without consuming the shared archive.
	return j.restore(r, c, v)
}
func versionAPI(w http.ResponseWriter, r *http.Request, c credentials, op string, d map[string]any) error {
	if limited("versions:"+c.u, 90) {
		return slow
	}
	j := historyJournal
	if j == nil {
		return problem{503, "История временно недоступна."}
	}
	p := field(d, "path")
	if op == "versions" {
		p = r.URL.Query().Get("path")
	}
	if !validPath(p, true) || liveHidden(p) {
		return bad
	}
	if op == "versions" {
		list, e := j.versions(c.u, p)
		if e != nil {
			return e
		}
		respond(w, 200, map[string]any{"items": list})
		return nil
	}
	if limited("recover:"+c.u, 15) {
		return slow
	}
	dest, e := j.recoverFile(r, c, p, field(d, "id"))
	if e != nil {
		return e
	}
	changed()
	respond(w, 200, map[string]any{"ok": true, "path": dest})
	return nil
}

// An edit session belongs to one running client. Multiple PCs can use
// the same account. Presence is advisory and never blocks another writer.
type editKey struct{ user, session string }
type editSession struct {
	paths        []string
	since, until time.Time
}

func addScopes(roots scopeSet, paths []string) {
	for _, p := range paths {
		roots[liveRoot(p)] = true
	}
}
func (b *liveBus) expireEditors(now time.Time) {
	roots := scopeSet{}
	for k, v := range b.editors {
		if !now.Before(v.until) {
			delete(b.editors, k)
			addScopes(roots, v.paths)
		}
	}
	if len(roots) > 0 {
		b.wake(roots)
	}
}
func (b *liveBus) setEditors(k editKey, paths []string, policy string, now time.Time) error {
	b.Lock()
	defer b.Unlock()
	if policy != b.policy {
		return denied
	}
	if b.editors == nil {
		b.editors = map[editKey]editSession{}
	}
	was, ok := b.editors[k]
	if !ok && len(paths) > 0 {
		if len(b.editors) >= 2048 {
			return slow
		}
		n := 0
		for key := range b.editors {
			if key.user == k.user {
				n++
			}
		}
		if n >= 32 {
			return slow
		}
	}
	if slices.Equal(was.paths, paths) && now.Before(was.until) {
		was.until = now.Add(55 * time.Second)
		b.editors[k] = was
		return nil
	}
	if len(paths) == 0 {
		if !ok {
			return nil
		}
		delete(b.editors, k)
	} else {
		b.editors[k] = editSession{paths, now, now.Add(55 * time.Second)}
	}
	roots := scopeSet{}
	addScopes(roots, was.paths)
	addScopes(roots, paths)
	b.wake(roots)
	return nil
}
func (b *liveBus) visibleEditors(roots scopeSet, now time.Time) []liveItem {
	out := []liveItem{}
	for k, s := range b.editors {
		if !now.Before(s.until) {
			continue
		}
		for _, p := range s.paths {
			if roots[liveRoot(p)] {
				out = append(out, liveItem{User: k.user, Action: "edit", Path: p, At: s.since.UnixMilli()})
			}
		}
	}
	sort.Slice(out, func(i, j int) bool {
		if out[i].At != out[j].At {
			return out[i].At > out[j].At
		}
		if out[i].User != out[j].User {
			return out[i].User < out[j].User
		}
		return out[i].Path < out[j].Path
	})
	if len(out) > 32 {
		return out[:32]
	}
	return out
}
func (b *liveBus) editAPI(w http.ResponseWriter, c credentials, d map[string]any) error {
	if limited("editing:"+c.u, 180) {
		return slow
	}
	key := editKey{c.u, field(d, "session")}
	raw, ok := d["paths"].([]any)
	if !ok || len(raw) > 16 || !lanHex.MatchString(key.session) {
		return bad
	}
	b.Lock()
	policy := b.policy
	b.Unlock()
	cfg, e := memberReadConfig()
	if e != nil {
		return e
	}
	roots := scopeSet{}
	for _, f := range cfg.Spaces {
		if cfg.users[c.u][f.ID] == "write" {
			roots[f.Name] = true
		}
	}
	paths := []string{}
	for _, item := range raw {
		p, ok := item.(string)
		if !ok || !validPath(p, true) || len(p) > 1500 || liveHidden(p) || strings.HasPrefix(p, "//") {
			return bad
		}
		if !roots[liveRoot(p)] {
			return denied
		}
		paths = append(paths, p)
	}
	sort.Strings(paths)
	if e = b.setEditors(key, slices.Compact(paths), policy, time.Now()); e != nil {
		return e
	}
	respond(w, 200, map[string]bool{"ok": true})
	return nil
}
