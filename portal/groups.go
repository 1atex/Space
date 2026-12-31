package main

import (
	"database/sql"
	"encoding/json"
	"maps"
	"net/http"
	"slices"
	"strings"
)

// Source grants stay separate from the effective ACL in access.json and DAV.
// A member changes by durable intent, with the same crash recovery as invites.
const groupSchema = `
CREATE TABLE IF NOT EXISTS group_defs(id TEXT PRIMARY KEY, rev TEXT NOT NULL, label TEXT NOT NULL, grants TEXT NOT NULL, members TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS group_roles(login TEXT NOT NULL, account INTEGER NOT NULL, folder TEXT NOT NULL,direct TEXT NOT NULL, PRIMARY KEY(login,folder));
CREATE TABLE IF NOT EXISTS group_pending(login TEXT PRIMARY KEY, account INTEGER NOT NULL, grants TEXT NOT NULL);
`
const (
	groupConflict memberError = "Настройки групп изменились. Обновите список участников и повторите."
	groupInvalid  memberError = "Проверьте название, список участников и доступ. В группе может быть до 200 участников и 64 папок."
	groupMismatch memberError = "Права изменились вне Space. Сверьте права участника с настройками групп."
)

type accessGroup struct {
	ID      string       `json:"id"`
	Rev     string       `json:"rev"`
	Name    string       `json:"name"`
	Grants  memberGrants `json:"grants"`
	Members []string     `json:"members"`
}
type groupList []accessGroup

func (s *memberStore) groups() (groupList, error) {
	rows, e := s.db.Query("SELECT id,rev,label,grants,members FROM group_defs ORDER BY id")
	if e != nil {
		return nil, e
	}
	defer rows.Close()
	gs := groupList{}
	for rows.Next() {
		var g accessGroup
		var grants, members string
		if e = rows.Scan(&g.ID, &g.Rev, &g.Name, &grants, &members); e != nil {
			return nil, e
		}
		if json.Unmarshal([]byte(grants), &g.Grants) != nil || json.Unmarshal([]byte(members), &g.Members) != nil || s.config.validate(g.Grants, false) != nil {
			return nil, groupMismatch
		}
		gs = append(gs, g)
	}
	return gs, rows.Err()
}
func (g accessGroup) save(tx *sql.Tx) error {
	grants, e := json.Marshal(g.Grants)
	if e != nil {
		return e
	}
	members, e := json.Marshal(g.Members)
	if e != nil {
		return e
	}
	_, e = tx.Exec("INSERT OR REPLACE INTO group_defs(id,rev,label,grants,members) VALUES(?,?,?,?,?)", g.ID, g.Rev, g.Name, string(grants), string(members))
	return e
}
func combine(a, b memberGrants) memberGrants {
	g := maps.Clone(a)
	for k, v := range b {
		if g[k] != "write" {
			g[k] = v
		}
	}
	return g
}
func (gs groupList) inherited(name string) (memberGrants, []string, string) {
	inherited := memberGrants{}
	var names, rev []string
	for _, g := range gs {
		if _, ok := slices.BinarySearch(g.Members, name); !ok {
			continue
		}
		inherited = combine(inherited, g.Grants)
		names = append(names, g.Name)
		rev = append(rev, g.Rev)
	}
	return inherited, names, strings.Join(rev, ".")
}
func (s *memberStore) individual(name string, account int64, inherited memberGrants) (memberGrants, error) {
	direct := maps.Clone(s.config.users[name])
	rows, e := s.db.Query("SELECT account,folder,direct FROM group_roles WHERE login=?", name)
	if e != nil {
		return nil, e
	}
	defer rows.Close()
	count := 0
	for rows.Next() {
		var id int64
		var folder, role string
		if e = rows.Scan(&id, &folder, &role); e != nil {
			return nil, e
		}
		if (account > 0 && id != account) || inherited[folder] == "" {
			return nil, groupMismatch
		}
		if role == "" {
			delete(direct, folder)
		} else {
			direct[folder] = role
		}
		count++
	}
	if e = rows.Err(); e != nil {
		return nil, e
	}
	if count != len(inherited) || !maps.Equal(combine(direct, inherited), s.config.users[name]) {
		return nil, groupMismatch
	}
	return direct, nil
}
func writeSources(tx *sql.Tx, name string, account int64, direct, inherited memberGrants) error {
	if _, e := tx.Exec("DELETE FROM group_roles WHERE login=?", name); e != nil {
		return e
	}
	for key := range inherited {
		if _, e := tx.Exec("INSERT INTO group_roles VALUES (?,?,?,?)", name, account, key, direct[key]); e != nil {
			return e
		}
	}
	return nil
}
func (s *memberStore) describeGroups(members []map[string]any) error {
	gs, e := s.groups()
	if e != nil {
		return e
	}
	for _, m := range members {
		name := field(m, "username")
		inherited, names, rev := gs.inherited(name)
		if len(inherited) == 0 {
			continue
		}
		direct, e := s.individual(name, 0, inherited)
		if e != nil {
			return e
		}
		m["personal"] = direct
		m["inherited"] = inherited
		m["groups"] = names
		m["groupRev"] = rev
	}
	return nil
}
func (s *memberStore) setIndividual(name string, direct memberGrants, u *memberUser, disable bool, rev string) error {
	gs, e := s.groups()
	if e != nil {
		return e
	}
	inherited, _, revision := gs.inherited(name)
	if !disable && revision != rev {
		return groupConflict
	}
	if !disable {
		if _, e = s.individual(name, u.ID, inherited); e != nil {
			return e
		}
	} else {
		inherited = memberGrants{}
	}
	effective := combine(direct, inherited)
	return s.stageWithGroups(name, effective, u, nil, func(tx *sql.Tx) error {
		if disable {
			for _, g := range gs {
				if i, found := slices.BinarySearch(g.Members, name); found {
					g.Members = slices.Delete(g.Members, i, i+1)
					g.Rev = memberRandomHex(12)
					if e := g.save(tx); e != nil {
						return e
					}
				}
			}
		}
		return writeSources(tx, name, u.ID, direct, inherited)
	})
}

func (s *memberStore) checkGrantFolders(grants memberGrants) error {
	for key := range grants {
		if s.checkedFolders[key] {
			continue
		}
		if _, e := s.admin.folder(key); e != nil {
			return e
		}
		if s.checkedFolders != nil {
			s.checkedFolders[key] = true
		}
	}
	return nil
}

func (s *memberStore) editGroup(d map[string]any, remove bool) (map[string]any, error) {
	gs, e := s.groups()
	if e != nil {
		return nil, e
	}
	id := field(d, "id")
	old := accessGroup{}
	next := groupList{}
	for _, g := range gs {
		if g.ID == id {
			old = g
		} else {
			next = append(next, g)
		}
	}
	if id == "" && (remove || len(gs) >= 128 || field(d, "rev") != "") {
		return nil, groupInvalid
	}
	if id != "" && (old.ID == "" || old.Rev != field(d, "rev")) {
		return nil, groupConflict
	}
	if id == "" {
		id = memberRandomHex(12)
	}
	target := accessGroup{ID: id, Rev: memberRandomHex(12), Name: strings.TrimSpace(field(d, "name"))}
	if !remove {
		raw, e := json.Marshal(d["members"])
		if e != nil || json.Unmarshal(raw, &target.Members) != nil || target.Members == nil || len(target.Members) > 200 || !workspaceLabelValid(target.Name) {
			return nil, groupInvalid
		}
		slices.Sort(target.Members)
		if len(slices.Compact(slices.Clone(target.Members))) != len(target.Members) {
			return nil, groupInvalid
		}
		for _, g := range next {
			if strings.EqualFold(target.Name, g.Name) {
				return nil, memberError("Группа с этим названием уже существует.")
			}
		}
		target.Grants, e = s.config.parseGrants(d["grants"], false)
		if e != nil || len(target.Grants) > 64 {
			return nil, groupInvalid
		}
		for k := range target.Grants {
			if wid, _ := workspaceField(k); wid != "" {
				return nil, memberBadGrants
			}
		}
		next = append(next, target)
	}
	// Validate every actor before persisting a batch. Account IDs bind a
	// recovered batch to the original accounts even after a backend restart.
	names := append(slices.Clone(old.Members), target.Members...)
	slices.Sort(names)
	names = slices.Compact(names)
	type change struct {
		name                         string
		account                      int64
		direct, inherited, effective memberGrants
	}
	plans := []change{}
	for _, name := range names {
		if name == s.config.Owner {
			return nil, memberOwnerProtected
		}
		if !memberName.MatchString(name) || s.config.users[name] == nil {
			return nil, memberMissing
		}
	}
	s.checkedFolders = make(map[string]bool)
	defer func() { s.checkedFolders = nil }()
	for _, name := range names {
		u, e := s.activeUser(name)
		if e != nil {
			return nil, e
		}
		prev, _, _ := gs.inherited(name)
		direct, e := s.individual(name, u.ID, prev)
		if e != nil {
			return nil, e
		}
		inherited, _, _ := next.inherited(name)
		effective := combine(direct, inherited)
		if e = s.checkGrantFolders(effective); e != nil {
			return nil, e
		}
		plans = append(plans, change{name, u.ID, direct, inherited, effective})
	}
	if e = s.transaction(func(tx *sql.Tx) error {
		if remove {
			if _, e := tx.Exec("DELETE FROM group_defs WHERE id=?", id); e != nil {
				return e
			}
		} else if e := target.save(tx); e != nil {
			return e
		}
		for _, p := range plans {
			if e := writeSources(tx, p.name, p.account, p.direct, p.inherited); e != nil {
				return e
			}
			if maps.Equal(p.effective, s.config.users[p.name]) {
				continue
			}
			raw, e := json.Marshal(p.effective)
			if e != nil {
				return e
			}
			if _, e = tx.Exec("INSERT INTO group_pending VALUES(?,?,?)", p.name, p.account, string(raw)); e != nil {
				return e
			}
		}
		return nil
	}); e != nil {
		return nil, e
	}
	if e = s.finishGroups(); e != nil {
		return nil, e
	}
	return map[string]any{"id": id, "rev": target.Rev, "ok": true}, nil
}

func (s *memberStore) finishGroups() error {
	touched := false
	defer func() {
		if touched {
			notifyChange()
		}
	}()
	for {
		var name, raw string
		var account int64
		e := s.db.QueryRow("SELECT login,account,grants FROM group_pending ORDER BY login LIMIT 1").Scan(&name, &account, &raw)
		if e == sql.ErrNoRows {
			return nil
		}
		if e != nil {
			return e
		}
		touched = true
		var grants memberGrants
		if json.Unmarshal([]byte(raw), &grants) != nil || !memberName.MatchString(name) || s.config.Owner == name || s.config.validate(grants, true) != nil {
			return groupMismatch
		}
		if !maps.Equal(grants, s.config.users[name]) {
			if e = s.authenticate(); e != nil {
				return e
			}
			u, e := s.activeUser(name)
			if e != nil {
				return e
			}
			if u.ID != account {
				return groupMismatch
			}
			if e = s.storeMember(name, grants, u); e != nil {
				return e
			}
		}
		if _, e = s.db.Exec("DELETE FROM group_pending WHERE login=?", name); e != nil {
			return e
		}
	}
}

func groupAction(actor, op string, d map[string]any) (map[string]any, error) {
	return memberSafe(memberWithStore(func(s *memberStore) (map[string]any, error) {
		if actor != s.config.Owner {
			return nil, memberDenied
		}
		if e := s.authenticate(); e != nil {
			return nil, e
		}
		if _, e := s.activeUser(actor); e != nil {
			return nil, e
		}
		switch op {
		case "groups":
			items, e := s.groups()
			return map[string]any{"items": items}, e
		case "group-save", "group-delete":
			return s.editGroup(d, op == "group-delete")
		case "group-devices", "group-revoke":
			return devices.administer(op, d)
		}
		return nil, memberDenied
	}))
}
func groupAPI(w http.ResponseWriter, r *http.Request, c credentials, op string, d map[string]any) error {
	if (op == "groups" || op == "group-devices") && r.Method != "GET" || op != "groups" && op != "group-devices" && r.Method != "POST" {
		return bad
	}
	if limited("groups:"+c.u, 120) {
		return slow
	}
	if e := authenticate(r, c); e != nil {
		return e
	}
	a, e := rights(c.u)
	if e != nil || !a.Owner {
		return denied
	}
	v, e := groupAction(c.u, op, d)
	if e == memberDenied {
		return denied
	}
	if e == groupConflict {
		return problem{409, e.Error()}
	}
	if e != nil {
		return problem{400, e.Error()}
	}
	respond(w, 200, v)
	return nil
}
