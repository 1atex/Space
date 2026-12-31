package main

import (
	"context"
	"encoding/json"
	"net/http"
	"strings"
	"time"
)

// Directory names only. A template carries no files, credentials, quotas,
// invitations or ACLs. Bound the total number of DAV requests and tree depth.
func (s *memberStore) saveTemplate(r *http.Request, c credentials, f memberSpace, name string) (map[string]any, error) {
	if r == nil || !workspaceLabelValid(name) {
		return nil, sharedName
	}
	release, e := rootLock(f.Name, true)
	if e != nil {
		return nil, e
	}
	defer release()
	ctx, cancel := context.WithTimeout(r.Context(), 30*time.Second)
	defer cancel()
	root := "/" + f.Name
	dirs := []string{""}
	for i := 0; i < len(dirs); i++ {
		children, e := davItems(r.WithContext(ctx), c, root+dirs[i], false, true)
		if e != nil {
			return nil, e
		}
		for _, entry := range children {
			if !entry.Dir {
				continue
			}
			dir := dirs[i] + "/" + entry.Name
			if len(dirs) > 256 || strings.Count(dir, "/") > 16 {
				return nil, rootTemplateLimit
			}
			if !validPath(root+dir, true) {
				return nil, sharedName
			}
			dirs = append(dirs, dir)
		}
	}
	raw, e := json.Marshal(dirs[1:])
	if e != nil {
		return nil, e
	}
	id := memberRandomHex(12)
	res, e := s.db.Exec("INSERT OR IGNORE INTO root_templates(id,title,dirs) VALUES(?,?,?)", id, name, string(raw))
	if e != nil {
		return nil, e
	}
	if n, _ := res.RowsAffected(); n != 1 {
		return nil, sharedName
	}
	return map[string]any{"id": id, "name": name, "count": len(dirs) - 1}, nil
}

func (s *memberStore) createWithTemplate(r *http.Request, c credentials, user *memberUser, d map[string]any) (map[string]any, error) {
	id := field(d, "templateId")
	if id == "" {
		return s.createShared(user, d)
	}
	if r == nil || user.Name != s.config.Owner {
		return nil, sharedDenied
	}
	var dirs []string
	var data string
	if e := s.db.QueryRow("SELECT dirs FROM root_templates WHERE id=?", id).Scan(&data); e != nil {
		return nil, rootConfirm
	}
	if json.Unmarshal([]byte(data), &dirs) != nil || len(dirs) > 256 {
		return nil, memberMismatch
	}
	root := "/" + strings.TrimSpace(field(d, "name"))
	for _, dir := range dirs {
		if !strings.HasPrefix(dir, "/") || !validPath(root+dir, true) || strings.Count(dir, "/") > 16 {
			return nil, sharedName
		}
	}
	release, e := rootLock(strings.TrimPrefix(root, "/"), false)
	if e != nil {
		return nil, e
	}
	defer release()
	out, e := s.createShared(user, d)
	if e != nil {
		return nil, e
	}
	ctx, cancel := context.WithTimeout(r.Context(), 30*time.Second)
	defer cancel()
	for _, dir := range dirs {
		if e = mutate(r.WithContext(ctx), c, "MKCOL", root+dir, ""); e != nil {
			notifyChange()
			return nil, rootTemplatePartial
		}
	}
	return out, nil
}
