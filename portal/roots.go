package main

import (
	"context"
	"errors"
	"net/http"
	"slices"
	"strings"
	"time"
)

const rootSchema = `
CREATE TABLE IF NOT EXISTS root_pending(singleton INTEGER PRIMARY KEY CHECK(singleton=1), plan TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS reserved_paths(name TEXT PRIMARY KEY);
CREATE TABLE IF NOT EXISTS root_archive(
 id TEXT PRIMARY KEY, title TEXT NOT NULL, gib INTEGER NOT NULL, used INTEGER NOT NULL,
 archived INTEGER NOT NULL, expires INTEGER NOT NULL, purging INTEGER NOT NULL DEFAULT 0);
CREATE INDEX IF NOT EXISTS archive_expiry ON root_archive(expires);
CREATE TABLE IF NOT EXISTS root_templates(id TEXT PRIMARY KEY, title TEXT UNIQUE NOT NULL, dirs TEXT NOT NULL);
`

const (
	rootBusy            memberError = "Папка занята. Дождитесь окончания передачи и повторите."
	rootLast            memberError = "Оставьте хотя бы одну доступную папку."
	rootReserved        memberError = "Это имя зарезервировано для защиты старых передач. Выберите новое имя."
	rootConfirm         memberError = "Проверьте название папки и обновите список."
	rootSmall           memberError = "Лимит меньше занятого места."
	rootTemplateLimit   memberError = "В шаблоне допускается до 256 подпапок и 16 уровней."
	rootTemplatePartial memberError = "Папка создана, но структуру удалось перенести только частично. Обновите список."
)

type archivedRoot struct {
	ID       string `json:"id"`
	Name     string `json:"name"`
	GiB      int64  `json:"quotaGiB"`
	Used     int64  `json:"usedBytes"`
	Archived int64  `json:"archived"`
	Expires  int64  `json:"expires"`
	Purging  bool   `json:"purging"`
}

const archiveSelect = "SELECT id,title,gib,used,archived,expires,purging FROM root_archive"

func (f *archivedRoot) scan(row interface{ Scan(...any) error }) error {
	return row.Scan(&f.ID, &f.Name, &f.GiB, &f.Used, &f.Archived, &f.Expires, &f.Purging)
}

func (s *memberStore) rootDetails(actor string, list []sharedRoot, result map[string]any) error {
	var usage map[string]int64
	var e error
	if len(list) > 1 {
		wanted := make(memberGrants, len(list))
		for _, root := range list {
			wanted[root.ID] = "write"
		}
		usage, e = s.admin.workspaceUsage(wanted)
		if e != nil {
			return e
		}
	}
	for i, f := range list {
		v, ok := usage[f.ID]
		if !ok {
			v, e = s.admin.folder(f.ID)
			if e != nil {
				return e
			}
		}
		list[i].UsedBytes = v
	}
	if actor != s.config.Owner {
		return nil
	}
	rows, e := s.db.Query(archiveSelect + " ORDER BY archived DESC")
	if e != nil {
		return e
	}
	defer rows.Close()
	archived := []archivedRoot{}
	for rows.Next() {
		var f archivedRoot
		if e = f.scan(rows); e != nil {
			return e
		}
		archived = append(archived, f)
	}
	if e = rows.Err(); e != nil {
		return e
	}
	result["archive"] = archived
	rows, e = s.db.Query("SELECT id,title,json_array_length(dirs) FROM root_templates ORDER BY title")
	if e != nil {
		return e
	}
	defer rows.Close()
	templates := []map[string]any{}
	for rows.Next() {
		var name, id string
		var n int
		if e = rows.Scan(&id, &name, &n); e != nil {
			return e
		}
		templates = append(templates, map[string]any{"id": id, "name": name, "count": n})
	}
	result["templates"] = templates
	return rows.Err()
}

func (s *memberStore) freshName(name string) error {
	if !workspaceLabelValid(name) {
		return sharedName
	}
	if e := s.checkReserved(name, false); e != nil {
		return e
	}
	for _, f := range s.config.Spaces {
		if strings.EqualFold(name, f.Name) {
			return sharedName
		}
	}
	return nil
}

func (s *memberStore) checkReserved(name string, workspace bool) error {
	lower := strings.ToLower(name)
	var banned bool
	if e := s.db.QueryRow("SELECT EXISTS(SELECT 1 FROM reserved_paths WHERE name=? OR (? AND instr(name,?)=1))", lower, workspace, lower+workspaceSep).Scan(&banned); e != nil {
		return e
	}
	if banned {
		return rootReserved
	}
	return nil
}

func (s *memberStore) rootAction(r *http.Request, c credentials, op string, d map[string]any) (map[string]any, error) {
	id, name := field(d, "folderId"), field(d, "name")
	ok := map[string]any{"ok": true}
	if op == "shared-leave" && c.u != s.config.Owner {
		if _, kind := workspaceField(id); kind != "" || s.config.users[c.u][id] == "" {
			return nil, sharedDenied
		}
		if len(s.config.users[c.u]) == 1 {
			return nil, rootLast
		}
		return ok, s.sharedMember(s.config.Owner, memberSpace{ID: id}, map[string]any{"username": c.u, "role": ""})
	}
	if c.u != s.config.Owner {
		return nil, sharedDenied
	}
	switch op {
	case "shared-preview":
		return s.previewAccess(field(d, "username"))
	case "shared-template-delete":
		res, e := s.db.Exec("DELETE FROM root_templates WHERE id=?", field(d, "id"))
		if e != nil {
			return nil, e
		}
		if n, _ := res.RowsAffected(); n != 1 {
			return nil, rootConfirm
		}
		return ok, nil
	case "shared-restore", "shared-purge":
		var a archivedRoot
		if e := a.scan(s.db.QueryRow(archiveSelect+" WHERE id=?", id)); e != nil || a.Purging || s.config.folders[id] || a.Expires <= time.Now().Unix() {
			return nil, rootConfirm
		}
		if op == "shared-purge" {
			if name != a.Name {
				return nil, rootConfirm
			}
			if _, e := s.db.Exec("UPDATE root_archive SET purging=1 WHERE id=?", id); e != nil {
				return nil, e
			}
			wakeArchiveCleanup()
			return ok, nil
		}
		if e := s.freshName(name); e != nil {
			return nil, e
		}
		return ok, s.changeRoot(r, c, op, memberSpace{ID: id, Name: a.Name, GiB: a.GiB}, name, a.GiB)
	}
	if _, kind := workspaceField(id); kind != "" {
		return nil, sharedDenied
	}
	for _, f := range s.config.Spaces {
		if f.ID != id {
			continue
		}
		switch op {
		case "shared-template":
			return s.saveTemplate(r, c, f, name)
		case "shared-inspect":
			return s.inspectRoot(r, c, f)
		case "shared-edit":
			if _, present := d["expectedName"]; present && field(d, "expectedName") != f.Name {
				return nil, rootConfirm
			}
			if _, present := d["expectedGiB"]; present && int64(memberNumber(d["expectedGiB"], 10240)) != f.GiB {
				return nil, rootConfirm
			}
			gib := int64(memberNumber(d["gib"], 10240))
			if gib <= 0 {
				return nil, sharedQuota
			}
			if f.Name != name {
				if e := s.freshName(name); e != nil {
					return nil, e
				}
			} else if gib == f.GiB {
				return ok, nil
			}
			return ok, s.changeRoot(r, c, op, f, name, gib)
		case "shared-archive":
			if len(s.config.Spaces) < 2 {
				return nil, rootLast
			}
			if name != f.Name {
				return nil, rootConfirm
			}
			return ok, s.changeRoot(r, c, op, f, "", 0)
		}
	}
	return nil, sharedDenied
}

func (s *memberStore) previewAccess(name string) (map[string]any, error) {
	user, e := s.activeUser(name)
	if e != nil {
		return nil, e
	}
	groups, e := s.groups()
	if e != nil {
		return nil, e
	}
	inherited, _, _ := groups.inherited(name)
	direct, e := s.individual(name, user.ID, inherited)
	if e != nil {
		return nil, e
	}
	items := []map[string]any{}
	for _, f := range s.config.Spaces {
		role := s.config.users[name][f.ID]
		if role == "" {
			continue
		}
		from := []string{}
		for _, g := range groups {
			if g.Grants[f.ID] != "" && slices.Contains(g.Members, name) {
				from = append(from, g.Name)
			}
		}
		items = append(items, map[string]any{"id": f.ID, "name": f.Name, "role": role, "direct": direct[f.ID], "groups": from})
	}
	return map[string]any{"items": items}, nil
}

func activeWrites(root string) int {
	live.Lock()
	count := 0
	for _, u := range live.uploads {
		if pathsOverlap(root, u.Path) && time.Now().UnixMilli()-u.At <= 45000 {
			count++
		}
	}
	live.Unlock()
	fileLocks.Lock()
	defer fileLocks.Unlock()
	for lock := range fileLocks.active {
		if !lock.read && slices.ContainsFunc(lock.paths, func(p string) bool { return pathsOverlap(root, p) }) {
			count++
		}
	}
	return count
}

func rootLock(name string, read bool) (func(), error) {
	ctx, cancel := context.WithTimeout(context.Background(), 150*time.Millisecond)
	defer cancel()
	release, e := lockPaths(ctx, read, "/"+name)
	if e != nil {
		return nil, rootBusy
	}
	return release, nil
}

func (s *memberStore) inspectRoot(r *http.Request, c credentials, f memberSpace) (map[string]any, error) {
	used, e := s.admin.folder(f.ID)
	if e != nil {
		return nil, e
	}
	var invites int
	e = s.db.QueryRow(`SELECT count(*) FROM invites AS i,json_each(i.grants) AS j WHERE i.revoked=0 AND i.expires>? AND i.used<i.uses AND j.key=?`, time.Now().UnixMilli(), f.ID).Scan(&invites)
	if e != nil {
		return nil, e
	}
	links, e := rootLinks(r, c, f, false)
	if e != nil {
		return nil, e
	}
	last := []string{}
	for _, login := range slices.Concat(f.Members, f.Readers) {
		if len(s.config.users[login]) == 1 {
			last = append(last, login)
		}
	}
	return map[string]any{"usedBytes": used, "members": len(f.Members) + len(f.Readers), "invites": invites, "links": links, "activeWrites": activeWrites("/" + f.Name), "lastFolder": last}, nil
}

func rootLinks(r *http.Request, c credentials, f memberSpace, closeLinks bool) (int, error) {
	root := "/" + f.Name
	count := 0
	if r != nil {
		links, e := shares(r, c, "shares", nil)
		if e != nil {
			return 0, e
		}
		for _, raw := range links.(map[string]any)["items"].([]any) {
			item := raw.(map[string]any)
			if !pathsOverlap(root, field(item, "path")) {
				continue
			}
			count++
			if closeLinks {
				if _, e = shares(r, c, "unshare", item); e != nil {
					return 0, e
				}
			}
		}
	}
	if quick != nil {
		db, e := quick.open(false)
		if e != nil {
			return 0, e
		}
		if db != nil {
			var n int
			pred := " FROM links WHERE path=? OR (path>=? AND path<?)"
			if e := db.QueryRow("SELECT count(*)"+pred, root, root+"/", root+"0").Scan(&n); e != nil {
				return 0, e
			}
			count += n
			if closeLinks {
				if _, e := db.Exec("DELETE"+pred, root, root+"/", root+"0"); e != nil {
					return 0, e
				}
			}
		}
	}
	db, e := guestDrops.open(false)
	if errors.Is(e, dropGone) {
		return count, nil
	}
	if e != nil {
		return 0, e
	}
	var n int
	if e = db.QueryRow("SELECT count(*) FROM links WHERE folder=? AND expires>?", f.ID, time.Now().UnixMilli()).Scan(&n); e != nil {
		return 0, e
	}
	if closeLinks {
		guestDrops.commit.Lock()
		defer guestDrops.commit.Unlock()
		if _, e = db.Exec("UPDATE links SET expires=0 WHERE folder=?", f.ID); e != nil {
			return 0, e
		}
	}
	return count + n, nil
}
