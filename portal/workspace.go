package main

import (
	"crypto/sha256"
	"database/sql"
	"encoding/hex"
	"maps"
	"regexp"
	"slices"
	"strings"
)

const workspaceSchema = `
CREATE TABLE IF NOT EXISTS workspaces (
 id TEXT PRIMARY KEY, title TEXT NOT NULL, ready_gib INTEGER NOT NULL,
 inbox_gib INTEGER NOT NULL, personal_gib INTEGER NOT NULL,
 owner_id INTEGER NOT NULL, pending INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS workspace_accounts (
 workspace TEXT NOT NULL, login TEXT NOT NULL, account_id INTEGER NOT NULL,
 PRIMARY KEY(workspace,login)
);`

const (
	workspaceNotFound   memberError = "Пространство не найдено."
	workspaceNameError  memberError = "Введите уникальное имя пространства до 60 символов без символов Windows и знака ·."
	workspaceQuotaError memberError = "Каждая квота должна быть от 1 до 10 240 ГиБ."
	workspaceSep                    = " · "
)

var workspaceKey = regexp.MustCompile("^ws_([a-f0-9]{24})_(ready|inbox|p[a-f0-9]{24})$")

type workspace struct {
	ID          string            `json:"id"`
	Name        string            `json:"name"`
	ReadyID     string            `json:"readyId"`
	InboxID     string            `json:"inboxId"`
	ReadyGiB    int64             `json:"readyGiB"`
	InboxGiB    int64             `json:"inboxGiB"`
	PersonalGiB int64             `json:"personalGiB"`
	Members     []workspacePerson `json:"members"`
	ownerID     int64
}
type workspacePerson struct {
	Username string `json:"username"`
	FolderID string `json:"folderId"`
	Active   bool   `json:"active"`
}

func workspacePersonal(id, name string) string {
	h := sha256.Sum256([]byte(name))
	return "ws_" + id + "_p" + hex.EncodeToString(h[:12])
}

func workspaceField(id string) (string, string) {
	p := workspaceKey.FindStringSubmatch(id)
	if p == nil {
		return "", ""
	}
	if len(p[2]) > 2 && p[2][0] == 'p' {
		return p[1], "personal"
	}
	return p[1], p[2]
}

// Use the original access.json format. The reserved folder IDs encode the
// relationship, so even reads that never open the membership DB can enforce it.
func workspaceFolderInfo(f memberSpace, dst map[string]any) {
	id, role := workspaceField(f.ID)
	if id == "" {
		return
	}
	label, who, _ := strings.Cut(f.Name, workspaceSep)
	dst["workspaceId"] = id
	dst["workspaceName"] = label
	dst["kind"] = role
	if role == "personal" {
		dst["personalUser"] = who
	}
}

func workspaceLabelValid(label string) bool {
	return memberPrintable(label, 1, 60) && len(label) <= 180 && !strings.ContainsAny(label, "·\\/:*?\"<>|") &&
		label == strings.TrimSpace(label) && !strings.HasSuffix(label, ".") && !memberDevice.MatchString(label) && !memberReserved.MatchString(label)
}

func (c *memberConfig) validateWorkspaces() error {
	labels := map[string]string{}
	names := map[string]bool{}
	for _, f := range c.Spaces {
		id, kind := workspaceField(f.ID)
		if id == "" {
			names[strings.ToLower(f.Name)] = true
			continue
		}
		label, suffix, ok := strings.Cut(f.Name, workspaceSep)
		if !ok || !workspaceLabelValid(label) || labels[id] != "" && labels[id] != label {
			return memberMismatch
		}
		labels[id] = label
		if len(f.Members) > 0 && kind != "personal" || len(f.Readers) > 0 && kind != "ready" {
			return memberMismatch
		}
		switch kind {
		case "ready":
			if suffix != "Готовое" {
				return memberMismatch
			}
			for _, u := range f.Readers {
				if c.users[u][workspacePersonal(id, u)] != "write" {
					return memberMismatch
				}
			}
		case "inbox":
			if suffix != "Входящие" {
				return memberMismatch
			}
		case "personal":
			if !memberName.MatchString(suffix) || suffix == c.Owner || workspacePersonal(id, suffix) != f.ID {
				return memberMismatch
			}
			for _, u := range f.Members {
				if u != suffix || c.users[u]["ws_"+id+"_ready"] != "read" {
					return memberMismatch
				}
			}
		}
	}
	for id, label := range labels {
		if names[strings.ToLower(label)] || !c.folders["ws_"+id+"_ready"] || !c.folders["ws_"+id+"_inbox"] {
			return memberMismatch
		}
	}
	return nil
}

// Drop links can address only the owner-only inbox, never an arbitrary path.
func workspaceInbox(id string) (memberSpace, error) {
	if !memberIDRE.MatchString(id) {
		return memberSpace{}, workspaceNotFound
	}
	cfg, err := memberReadConfig()
	if err != nil {
		return memberSpace{}, err
	}
	for _, f := range cfg.Spaces {
		if f.ID == "ws_"+id+"_inbox" {
			return f, nil
		}
	}
	return memberSpace{}, workspaceNotFound
}

func (w *workspace) init() {
	w.ReadyID = "ws_" + w.ID + "_ready"
	w.InboxID = "ws_" + w.ID + "_inbox"
	w.Members = []workspacePerson{}
}
func (w *workspace) fixed() []memberSpace {
	return []memberSpace{
		{ID: w.ReadyID, Name: w.Name + workspaceSep + "Готовое", GiB: w.ReadyGiB},
		{ID: w.InboxID, Name: w.Name + workspaceSep + "Входящие", GiB: w.InboxGiB},
	}
}
func (w *workspace) personal(name string) memberSpace {
	return memberSpace{ID: workspacePersonal(w.ID, name), Name: w.Name + workspaceSep + name, GiB: w.PersonalGiB}
}
func (w *workspace) data() map[string]any {
	return map[string]any{"id": w.ID, "name": w.Name, "readyId": w.ReadyID, "inboxId": w.InboxID, "readyGiB": w.ReadyGiB,
		"inboxGiB": w.InboxGiB, "personalGiB": w.PersonalGiB, "members": w.Members}
}

func (s *memberStore) workspaces(where string, args ...any) ([]workspace, error) {
	rows, e := s.db.Query("SELECT id,title,ready_gib,inbox_gib,personal_gib,owner_id,pending FROM workspaces WHERE "+where+" ORDER BY rowid DESC", args...)
	if e != nil {
		return nil, e
	}
	defer rows.Close()
	items := []workspace{}
	for rows.Next() {
		var w workspace
		var pending bool
		if e = rows.Scan(&w.ID, &w.Name, &w.ReadyGiB, &w.InboxGiB, &w.PersonalGiB, &w.ownerID, &pending); e != nil {
			return nil, e
		}
		if !memberIDRE.MatchString(w.ID) || !workspaceLabelValid(w.Name) || w.ownerID <= 0 {
			return nil, memberMismatch
		}
		w.init()
		if !pending {
			found := 0
			for _, f := range s.config.Spaces {
				id, kind := workspaceField(f.ID)
				if id != w.ID {
					continue
				}
				label, who, _ := strings.Cut(f.Name, workspaceSep)
				if label != w.Name {
					return nil, memberMismatch
				}
				switch kind {
				case "ready":
					if w.ReadyGiB != f.GiB {
						return nil, memberMismatch
					}
					found++
				case "inbox":
					if w.InboxGiB != f.GiB {
						return nil, memberMismatch
					}
					found++
				case "personal":
					if w.PersonalGiB != f.GiB {
						return nil, memberMismatch
					}
					w.Members = append(w.Members, workspacePerson{who, f.ID, len(f.Members) > 0})
				}
			}
			if found != 2 {
				return nil, memberMismatch
			}
		}
		items = append(items, w)
	}
	return items, rows.Err()
}
func (s *memberStore) workspace(id string) (workspace, error) {
	if !memberIDRE.MatchString(id) {
		return workspace{}, workspaceNotFound
	}
	items, err := s.workspaces("id=? AND pending=0", id)
	if err != nil {
		return workspace{}, err
	}
	if len(items) != 1 {
		return workspace{}, workspaceNotFound
	}
	return items[0], nil
}
func (s *memberStore) createWorkspace(d map[string]any) (map[string]any, error) {
	name := strings.TrimSpace(field(d, "name"))
	if !workspaceLabelValid(name) {
		return nil, workspaceNameError
	}
	w := workspace{ID: memberRandomHex(12), Name: name, ReadyGiB: int64(memberNumber(d["readyGiB"], 10240)), InboxGiB: int64(memberNumber(d["inboxGiB"], 10240)), PersonalGiB: int64(memberNumber(d["personalGiB"], 10240))}
	if w.ReadyGiB == 0 || w.InboxGiB == 0 || w.PersonalGiB == 0 {
		return nil, workspaceQuotaError
	}
	w.init()
	if err := s.checkReserved(name, true); err != nil {
		return nil, err
	}
	for _, f := range s.config.Spaces {
		if strings.EqualFold(name, f.Name) || strings.HasPrefix(strings.ToLower(f.Name), strings.ToLower(name)+workspaceSep) {
			return nil, workspaceNameError
		}
	}
	// No durable intent until the whole plan has passed validation.
	candidate := &memberConfig{Owner: s.config.Owner, Spaces: append(slices.Clone(s.config.Spaces), w.fixed()...)}
	if candidate.plan() != nil {
		return nil, workspaceNameError
	}
	if err := s.authenticate(); err != nil {
		return nil, err
	}
	owner, e := s.admin.user(s.config.Owner)
	if e != nil {
		return nil, e
	}
	if _, e = s.config.live(s.config.Owner, owner); e != nil || owner.ID <= 0 {
		return nil, memberMismatch
	}
	w.ownerID = owner.ID
	if _, e = s.db.Exec("INSERT INTO workspaces(id,title,ready_gib,inbox_gib,personal_gib,owner_id,pending) VALUES(?,?,?,?,?,?,1)", w.ID, w.Name, w.ReadyGiB, w.InboxGiB, w.PersonalGiB, w.ownerID); e != nil {
		return nil, e
	}
	if e = s.finishWorkspace(); e != nil {
		return nil, e
	}
	return w.data(), nil
}

// A folder POST may have succeeded despite a lost response. Verify ownership
// and the exact physical path with a fresh GET before exposing any mount.
func (a *memberAdmin) ensureFolder(id string) error {
	var f *memberFolder
	if err := a.request("GET", "/folders/"+id, nil, &f, true); err != nil {
		return err
	}
	if f != nil {
		return f.check(id)
	}
	body := map[string]any{"name": id, "mapped_path": "/srv/sftpgo/data/spaces/" + id, "description": memberMark()}
	postErr := a.request("POST", "/folders", body, nil, false)
	if _, err := a.folder(id); err != nil {
		if postErr != nil {
			return postErr
		}
		return err
	}
	return nil
}

func (s *memberStore) mountForOwner(w workspace, add []memberSpace) error {
	if err := s.authenticate(); err != nil {
		return err
	}
	original := s.config
	cfg := &memberConfig{Owner: original.Owner, Spaces: slices.Clone(original.Spaces)}
	for _, f := range add {
		if !original.folders[f.ID] {
			if err := s.checkReserved(f.Name, false); err != nil {
				return err
			}
			cfg.Spaces = append(cfg.Spaces, f)
		}
	}
	if err := cfg.plan(); err != nil {
		return err
	}
	owner, err := s.admin.user(cfg.Owner)
	if err != nil {
		return err
	}
	if !owner.managed(cfg.Owner, "") || owner.ID != w.ownerID {
		return memberMismatch
	}
	expected := memberExpected(cfg, cfg.Owner, cfg.users[cfg.Owner], owner.Filters.Web)
	if !owner.same(expected) && !owner.same(memberExpected(original, original.Owner, original.users[original.Owner], owner.Filters.Web)) {
		return memberMismatch
	}
	for _, f := range add {
		if err = s.admin.ensureFolder(f.ID); err != nil {
			return err
		}
	}
	if !owner.same(expected) {
		body, e := memberBody(cfg.Owner, expected, owner)
		if e != nil {
			return e
		}
		// Keep the owner's live WebDAV transfers alive. This is purely additive.
		if err = s.admin.request("PUT", "/users/"+cfg.Owner+"?disconnect=0", body, nil, false); err != nil {
			return err
		}
	}
	if len(cfg.Spaces) != len(original.Spaces) {
		if err = cfg.save(); err != nil {
			return err
		}
		s.config = cfg
	}
	return nil
}

func (s *memberStore) finishWorkspace() error {
	pending, err := s.workspaces("pending=1")
	if err != nil {
		return err
	}
	for _, w := range pending {
		if err = s.mountForOwner(w, w.fixed()); err != nil {
			return err
		}
		if _, err = s.db.Exec("UPDATE workspaces SET pending=0 WHERE id=?", w.ID); err != nil {
			return err
		}
	}
	return nil
}

// An existing disabled account can only regain its own personal mount. A
// replacement SFTPGo account with the same spelling cannot inherit old files.
func (s *memberStore) bindWorkspace(w workspace, name string, account int64) error {
	var bound int64
	err := s.db.QueryRow("SELECT account_id FROM workspace_accounts WHERE workspace=? AND login=?", w.ID, name).Scan(&bound)
	if err == sql.ErrNoRows {
		if s.config.folders[workspacePersonal(w.ID, name)] {
			return memberMismatch
		}
		_, err = s.db.Exec("INSERT INTO workspace_accounts(workspace,login,account_id) VALUES(?,?,?)", w.ID, name, account)
		return err
	}
	if err != nil {
		return err
	}
	if bound != account {
		return memberMismatch
	}
	return nil
}

func (s *memberStore) completeGrants(name string, account int64, g memberGrants) error {
	for key, role := range maps.Clone(g) {
		id, kind := workspaceField(key)
		if id == "" {
			continue
		}
		if kind == "personal" && role == "write" && key == workspacePersonal(id, name) && g["ws_"+id+"_ready"] == "read" {
			continue
		}
		if kind != "ready" || role != "read" {
			return memberBadGrants
		}
		personal := workspacePersonal(id, name)
		if g[personal] == "write" && s.config.folders[personal] {
			continue
		}
		w, err := s.workspace(id)
		if err != nil {
			return err
		}
		if err = s.bindWorkspace(w, name, account); err != nil {
			return err
		}
		if !s.config.folders[personal] {
			if err = s.mountForOwner(w, []memberSpace{w.personal(name)}); err != nil {
				return err
			}
		}
		g[personal] = "write"
	}
	return nil
}

func (s *memberStore) workspaceMember(d map[string]any) error {
	w, err := s.workspace(field(d, "workspaceId"))
	if err != nil {
		return err
	}
	name := field(d, "username")
	active, ok := d["active"].(bool)
	if !ok || !memberName.MatchString(name) {
		return memberBadName
	}
	if name == s.config.Owner {
		return memberOwnerProtected
	}
	old := s.config.users[name]
	f := w.personal(name)
	if old == nil && !s.config.folders[f.ID] {
		return memberMissing
	}
	if err = s.authenticate(); err != nil {
		return err
	}
	current, err := s.admin.user(name)
	if err != nil {
		return err
	}
	if !current.managed(name, "") || current.ID <= 0 {
		return memberMissing
	}
	if old != nil {
		if _, err = s.config.live(name, current); err != nil {
			return err
		}
	} else if current.Status != 0 {
		return memberMismatch
	}
	if active && !s.config.folders[f.ID] {
		if err = s.checkReserved(f.Name, false); err != nil {
			return err
		}
		candidate := &memberConfig{Owner: s.config.Owner, Spaces: append(slices.Clone(s.config.Spaces), f)}
		if candidate.plan() != nil {
			return workspaceNameError
		}
	}
	if !active && !s.config.folders[f.ID] {
		return memberMissing
	}
	if err = s.bindWorkspace(w, name, current.ID); err != nil {
		return err
	}
	if (old[w.ReadyID] == "read") == active {
		return nil
	}
	g := memberGrants{}
	maps.Copy(g, old)
	if active {
		g[w.ReadyID] = "read"
	} else {
		delete(g, w.ReadyID)
		delete(g, f.ID)
	}
	return s.storeMember(name, g, current)
}

// The router supplies an authenticated username, never a form field. Reserve
// an invite slot together with the durable intent, preserving other mounts.
// A removed participant cannot restore access with a forwarded invitation.
func (s *memberStore) acceptWorkspace(token, name string) (map[string]any, error) {
	if !memberName.MatchString(name) || s.config.users[name] == nil {
		return nil, memberDenied
	}
	inv, err := s.lookupInvite(token, true)
	if err != nil {
		return nil, err
	}
	id := inv.workspaceID()
	if id == "" {
		return nil, memberBadInvite
	}
	w, err := s.workspace(id)
	if err != nil {
		return nil, err
	}
	if err = s.authenticate(); err != nil {
		return nil, err
	}
	current, err := s.admin.user(name)
	if err != nil {
		return nil, err
	}
	if _, err = s.config.live(name, current); err != nil {
		return nil, err
	}
	if current.ID <= 0 {
		return nil, memberMismatch
	}
	old := s.config.users[name]
	if old[w.ReadyID] != "" {
		return map[string]any{"ok": true, "workspaceId": id, "already": true}, nil
	}
	if inv.used >= inv.limit {
		return nil, memberBadInvite
	}
	f := w.personal(name)
	if err = s.checkReserved(f.Name, false); err != nil {
		return nil, err
	}
	if s.config.folders[f.ID] {
		return nil, memberError("Доступ к пространству закрыт. Попросите владельца подключить вас снова.")
	}
	candidate := &memberConfig{Owner: s.config.Owner, Spaces: append(slices.Clone(s.config.Spaces), f)}
	if candidate.plan() != nil {
		return nil, workspaceNameError
	}
	g := maps.Clone(old)
	g[w.ReadyID] = "read"
	if err = s.stageMember(name, g, current, inv); err != nil {
		return nil, err
	}
	return map[string]any{"ok": true, "workspaceId": id, "already": false}, nil
}
