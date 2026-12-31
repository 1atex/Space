package main

import (
	"database/sql"
	"encoding/json"
	"errors"
	"net/http"
	"slices"
	"strings"
	"time"
)

// A root operation updates multiple DAV accounts. Only the exact old and
// desired policies are legal during recovery. Never retarget a recycled login.
type rootPlan struct {
	Op            string
	Folder        memberSpace
	Before, After memberConfig
	Accounts      map[string]int64
	Used, At      int64
}

func (s *memberStore) changeRoot(r *http.Request, c credentials, op string, f memberSpace, name string, gib int64) error {
	p := rootPlan{Op: op, Folder: f, Before: *s.config, After: memberConfig{Owner: s.config.Owner, Spaces: slices.Clone(s.config.Spaces)}, Accounts: map[string]int64{}, At: time.Now().Unix()}
	if op == "shared-restore" {
		p.After.Spaces = append(p.After.Spaces, memberSpace{ID: f.ID, Name: name, GiB: gib})
	} else {
		index := slices.IndexFunc(p.After.Spaces, func(v memberSpace) bool { return v.ID == f.ID })
		if index < 0 {
			return memberMismatch
		}
		if op == "shared-archive" {
			p.After.Spaces = slices.Delete(p.After.Spaces, index, index+1)
		} else {
			p.After.Spaces[index].Name = name
			p.After.Spaces[index].GiB = gib
		}
	}
	if e := p.After.plan(); e != nil {
		return sharedName
	}
	if activeWrites("/"+f.Name) > 0 {
		return rootBusy
	}
	unlock, e := rootLock(f.Name, false)
	if e != nil {
		return e
	}
	defer unlock()
	p.Used, e = s.admin.folder(f.ID)
	if e != nil {
		return e
	}
	if gib > 0 && p.Used > gib<<30 && op == "shared-edit" && gib < f.GiB {
		return rootSmall
	}
	for login, roles := range s.config.users {
		if login != s.config.Owner && roles[f.ID] == "" {
			continue
		}
		u, e := s.activeUser(login)
		if e != nil {
			return e
		}
		p.Accounts[login] = u.ID
	}
	if op == "shared-archive" || op == "shared-edit" && name != f.Name {
		if _, e = rootLinks(r, c, f, true); e != nil {
			return e
		}
	}
	data, e := json.Marshal(p)
	if e != nil {
		return e
	}
	if _, e = s.db.Exec("INSERT INTO root_pending VALUES(1,?)", string(data)); e != nil {
		return e
	}
	return s.applyRoot(&p)
}

func sameConfig(a, b *memberConfig) bool {
	x, _ := json.Marshal(a)
	y, _ := json.Marshal(b)
	return string(x) == string(y)
}

func (s *memberStore) recoverRoot() error {
	var raw string
	e := s.db.QueryRow("SELECT plan FROM root_pending WHERE singleton=1").Scan(&raw)
	if errors.Is(e, sql.ErrNoRows) {
		return nil
	}
	if e != nil {
		return e
	}
	var p rootPlan
	if json.Unmarshal([]byte(raw), &p) != nil || p.Before.plan() != nil || p.After.plan() != nil ||
		p.Before.Owner != s.config.Owner || p.After.Owner != s.config.Owner ||
		!sameConfig(s.config, &p.Before) && !sameConfig(s.config, &p.After) {
		return memberMismatch
	}
	unlock, e := rootLock(p.Folder.Name, false)
	if e != nil {
		return e
	}
	defer unlock()
	if e = s.authenticate(); e != nil {
		return e
	}
	if _, e = s.admin.folder(p.Folder.ID); e != nil {
		return e
	}
	return s.applyRoot(&p)
}

func (s *memberStore) applyRoot(p *rootPlan) error {
	defer notifyChange()
	for login, id := range p.Accounts {
		if !memberName.MatchString(login) || id <= 0 {
			return memberMismatch
		}
		u, e := s.admin.user(login)
		if e != nil {
			return e
		}
		if !u.managed(login, "") || u.ID != id {
			return memberMismatch
		}
		target := memberExpected(&p.After, login, p.After.users[login], u.Filters.Web)
		if u.same(target) {
			continue
		}
		if !u.same(memberExpected(&p.Before, login, p.Before.users[login], u.Filters.Web)) {
			return memberMismatch
		}
		body, e := memberBody(login, target, u)
		if e != nil {
			return e
		}
		if e = s.admin.request("PUT", "/users/"+login+"?disconnect=1", body, nil, false); e != nil {
			return e
		}
	}
	if p.Op == "shared-edit" && historyJournal != nil {
		for _, next := range p.After.Spaces {
			if next.ID == p.Folder.ID && next.Name != p.Folder.Name {
				if e := historyJournal.renameRoot(p.Folder.ID, p.Folder.Name, next.Name); e != nil {
					return e
				}
			}
		}
	}
	if e := p.After.save(); e != nil {
		return e
	}
	s.config = &p.After
	return s.transaction(func(tx *sql.Tx) error {
		f := p.Folder
		if p.Op == "shared-archive" {
			if _, e := tx.Exec("INSERT INTO root_archive(id,title,gib,used,archived,expires) VALUES(?,?,?,?,?,?)", f.ID, f.Name, f.GiB, p.Used, p.At, p.At+30*86400); e != nil {
				return e
			}
			if e := p.retireAccess(tx); e != nil {
				return e
			}
		} else if p.Op == "shared-restore" {
			if _, e := tx.Exec("DELETE FROM root_archive WHERE id=?", f.ID); e != nil {
				return e
			}
		} else {
			for _, next := range p.After.Spaces {
				if next.ID == f.ID {
					if _, e := tx.Exec("UPDATE shared_roots SET title=?,gib=? WHERE id=?", next.Name, next.GiB, f.ID); e != nil {
						return e
					}
				}
			}
		}
		if !slices.ContainsFunc(p.After.Spaces, func(v memberSpace) bool { return v.Name == f.Name }) {
			if _, e := tx.Exec("INSERT OR IGNORE INTO reserved_paths VALUES(?)", strings.ToLower(f.Name)); e != nil {
				return e
			}
		}
		_, e := tx.Exec("DELETE FROM root_pending")
		return e
	})
}

// Keep file versions attached to the same folder ID across a rename. Do not
// migrate an archived folder's old versions into a newly shared namespace.
func (j *journal) renameRoot(id, oldName, newName string) error {
	oldPrefix, newPrefix := "/"+oldName+"/", "/"+newName+"/"
	_, e := j.db.Exec(`UPDATE events SET
 path=CASE WHEN instr(path,?1)=1 THEN ?2||substr(path,length(?1)+1) ELSE path END,
 dest=CASE WHEN instr(dest,?1)=1 THEN ?2||substr(dest,length(?1)+1) ELSE dest END
 WHERE space=?3 AND (instr(path,?1)=1 OR instr(dest,?1)=1)`, oldPrefix, newPrefix, id)
	return e
}

func (p *rootPlan) retireAccess(tx *sql.Tx) error {
	id := p.Folder.ID
	for _, stmt := range []string{
		"UPDATE invites SET revoked=1 WHERE id IN (SELECT i.id FROM invites AS i,json_each(i.grants) AS j WHERE j.key=?)",
		"DELETE FROM group_roles WHERE folder=?",
		"DELETE FROM shared_roots WHERE id=?",
		"DELETE FROM shared_issued WHERE folder=?",
	} {
		if _, e := tx.Exec(stmt, id); e != nil {
			return e
		}
	}
	// Keep the group itself even when its last folder was archived.
	rows, e := tx.Query("SELECT id,grants,members FROM group_defs")
	if e != nil {
		return e
	}
	defer rows.Close()
	var touched []accessGroup
	for rows.Next() {
		var g accessGroup
		var grants, members string
		if e = rows.Scan(&g.ID, &grants, &members); e != nil {
			return e
		}
		if json.Unmarshal([]byte(grants), &g.Grants) != nil || json.Unmarshal([]byte(members), &g.Members) != nil {
			return groupMismatch
		}
		if g.Grants[id] == "" {
			continue
		}
		delete(g.Grants, id)
		g.Members = slices.DeleteFunc(g.Members, func(name string) bool { return p.After.users[name] == nil })
		touched = append(touched, g)
	}
	if e = rows.Err(); e != nil {
		return e
	}
	for _, g := range touched {
		grants, e := json.Marshal(g.Grants)
		if e != nil {
			return e
		}
		members, e := json.Marshal(g.Members)
		if e != nil {
			return e
		}
		if _, e = tx.Exec("UPDATE group_defs SET rev=?,grants=?,members=? WHERE id=?", memberRandomHex(12), string(grants), string(members), g.ID); e != nil {
			return e
		}
	}
	for name := range p.Accounts {
		if p.After.users[name] != nil {
			continue
		}
		if _, e = tx.Exec("DELETE FROM shared_permits WHERE login=?", name); e != nil {
			return e
		}
		if _, e = tx.Exec("INSERT OR IGNORE INTO taken(login) VALUES(?)", name); e != nil {
			return e
		}
	}
	return nil
}
