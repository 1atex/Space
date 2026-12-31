package main

import (
	"database/sql"
	"errors"
	"maps"
	"net/http"
	"slices"
	"strings"
)

// Share metadata travels with the invitation DB. ACLs stay in access.json and
// SFTPGo. A second account reusing a login cannot inherit delegated authority.
const sharedSchema = `
CREATE TABLE IF NOT EXISTS shared_roots(
 id TEXT PRIMARY KEY,title TEXT NOT NULL,gib INTEGER NOT NULL,
 owner_id INTEGER NOT NULL, creator TEXT NOT NULL, creator_id INTEGER NOT NULL,
 pending INTEGER NOT NULL, delegated INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS shared_permits(login TEXT PRIMARY KEY,account_id INTEGER NOT NULL,gib INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS shared_issued(invite TEXT PRIMARY KEY,creator TEXT NOT NULL,folder TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS shared_exclusions(login TEXT NOT NULL,invite TEXT NOT NULL,PRIMARY KEY(login,invite));
`

const (
	sharedName      memberError = "Выберите свободное имя папки до 60 символов без знака · и запрещённых символов Windows."
	sharedDenied    memberError = "Управлять папкой может только её создатель или владелец диска."
	sharedQuota     memberError = "Проверьте доступный лимит для общих папок."
	sharedOldInvite memberError = "Доступ уже менялся. Попросите новое приглашение."
)

func sharedAPI(w http.ResponseWriter, r *http.Request, c credentials, op string, d map[string]any) error {
	if (op == "shared" && r.Method != "GET") || (op != "shared" && r.Method != "POST") {
		return bad
	}
	if limited("shared:"+c.u, 120) {
		return slow
	}
	if e := authenticate(r, c); e != nil {
		return e
	}
	out, e := sharedRequest(r, c, op, d)
	if e != nil {
		if errors.Is(e, sharedDenied) || errors.Is(e, memberDenied) {
			return problem{403, e.Error()}
		}
		return problem{400, e.Error()}
	}
	switch op {
	case "shared-member", "shared-create", "shared-accept", "shared-permit", "shared-leave":
		notifyChange()
	}
	respond(w, 200, out)
	return nil
}

// Always take the actor from the authenticated session. A supplied username
// denotes the target, never the identity that grants or accepts access.
func sharedAction(actor, op string, d map[string]any) (map[string]any, error) {
	return sharedRequest(nil, credentials{u: actor}, op, d)
}

func sharedRequest(r *http.Request, c credentials, op string, d map[string]any) (map[string]any, error) {
	actor := c.u
	return memberSafe(memberWithStore(func(s *memberStore) (map[string]any, error) {
		if !memberName.MatchString(actor) || s.config.users[actor] == nil {
			return nil, memberDenied
		}
		if err := s.authenticate(); err != nil {
			return nil, err
		}
		user, err := s.activeUser(actor)
		if err != nil {
			return nil, err
		}
		switch op {
		case "shared":
			return s.sharedList(user)
		case "shared-permit":
			if actor != s.config.Owner {
				return nil, memberDenied
			}
			return map[string]any{"ok": true}, s.permitShared(d)
		case "shared-create":
			return s.createWithTemplate(r, c, user, d)
		case "shared-accept":
			return s.acceptShared(user, field(d, "token"))
		case "shared-member", "shared-invite", "shared-revoke":
			id := field(d, "folderId")
			if _, kind := workspaceField(id); kind != "" || !s.config.folders[id] || s.config.users[actor][id] != "write" {
				return nil, sharedDenied
			}
			if actor != s.config.Owner {
				var authorized bool
				if err = s.db.QueryRow("SELECT EXISTS(SELECT 1 FROM shared_roots WHERE id=? AND creator=? AND creator_id=? AND delegated=1 AND pending=0)", id, actor, user.ID).Scan(&authorized); err != nil {
					return nil, err
				}
				if !authorized {
					return nil, sharedDenied
				}
			}
			for _, root := range s.config.Spaces {
				if root.ID != id {
					continue
				}
				switch op {
				case "shared-invite":
					req := map[string]any{"label": root.Name, "days": d["days"], "limit": d["limit"], "grants": memberGrants{id: field(d, "role")}}
					return s.createFor(req, actor)
				case "shared-member":
					return map[string]any{"ok": true}, s.sharedMember(actor, root, d)
				case "shared-revoke":
					return map[string]any{"ok": true}, s.revokeShared(id, field(d, "id"))
				}
			}
		}
		return s.rootAction(r, c, op, d)
	}))
}
func (s *memberStore) activeUser(login string) (*memberUser, error) {
	if !memberName.MatchString(login) || s.config.users[login] == nil {
		return nil, memberMissing
	}
	u, e := s.admin.user(login)
	if e != nil {
		return nil, e
	}
	if _, e = s.config.live(login, u); e != nil {
		return nil, e
	}
	if u.ID <= 0 {
		return nil, memberMismatch
	}
	return u, nil
}
func (s *memberStore) permitShared(d map[string]any) error {
	target := field(d, "username")
	if target == s.config.Owner {
		return memberOwnerProtected
	}
	u, e := s.activeUser(target)
	if e != nil {
		return e
	}
	n := memberNumber(d["gib"], 10240)
	if n == 0 {
		if d["gib"] != float64(0) && d["gib"] != 0 {
			return sharedQuota
		}
		_, e = s.db.Exec("DELETE FROM shared_permits WHERE login=?", target)
	} else {
		_, e = s.db.Exec("INSERT OR REPLACE INTO shared_permits(login,account_id,gib) VALUES(?,?,?)", target, u.ID, n)
	}
	return e
}
func (s *memberStore) addSharedPermits(members []map[string]any) error {
	rows, e := s.db.Query("SELECT login,gib FROM shared_permits")
	if e != nil {
		return e
	}
	defer rows.Close()
	budgets := map[string]int{}
	for rows.Next() {
		var name string
		var n int
		if e = rows.Scan(&name, &n); e != nil {
			return e
		}
		budgets[name] = n
	}
	for _, u := range members {
		u["sharedGiB"] = budgets[field(u, "username")]
	}
	return rows.Err()
}
func (s *memberStore) sharedBudget(u *memberUser) (int64, int64, error) {
	if u.Name == s.config.Owner {
		return 10240, 10240, nil
	}
	var budget, used int64
	if e := s.db.QueryRow("SELECT COALESCE(SUM(gib),0) FROM shared_permits WHERE login=? AND account_id=?", u.Name, u.ID).Scan(&budget); e != nil {
		return 0, 0, e
	}
	if e := s.db.QueryRow("SELECT COALESCE(SUM(gib),0) FROM shared_roots WHERE creator=? AND creator_id=?", u.Name, u.ID).Scan(&used); e != nil {
		return 0, 0, e
	}
	return budget, max(0, budget-used), nil
}

type sharedRoot struct {
	ID        string              `json:"id"`
	Name      string              `json:"name"`
	Manager   string              `json:"manager"`
	QuotaGiB  int64               `json:"quotaGiB"`
	UsedBytes int64               `json:"usedBytes"`
	Members   []map[string]string `json:"members"`
	Invites   []map[string]any    `json:"invites"`
}

func (s *memberStore) sharedList(u *memberUser) (map[string]any, error) {
	budget, remaining, e := s.sharedBudget(u)
	if e != nil {
		return nil, e
	}
	managers := map[string]string{}
	rows, e := s.db.Query("SELECT id,creator,creator_id FROM shared_roots WHERE delegated=1 AND pending=0")
	if e != nil {
		return nil, e
	}
	defer rows.Close()
	for rows.Next() {
		var id, name string
		var account int64
		if e = rows.Scan(&id, &name, &account); e != nil {
			return nil, e
		}
		if s.config.users[name][id] == "write" && (u.Name == s.config.Owner || name == u.Name && account == u.ID) {
			managers[id] = name
		}
	}
	if e = rows.Err(); e != nil {
		return nil, e
	}
	invites, e := s.allInvites()
	if e != nil {
		return nil, e
	}
	byRoot := map[string][]map[string]any{}
	for _, v := range invites {
		g := v["grants"].(memberGrants)
		if len(g) == 1 {
			for key := range g {
				byRoot[key] = append(byRoot[key], v)
			}
		}
	}
	list := []sharedRoot{}
	for _, f := range s.config.Spaces {
		if _, kind := workspaceField(f.ID); kind != "" {
			continue
		}
		if u.Name != s.config.Owner && managers[f.ID] != u.Name {
			continue
		}
		item := sharedRoot{ID: f.ID, Name: f.Name, QuotaGiB: f.GiB, Manager: managers[f.ID], Members: []map[string]string{}, Invites: byRoot[f.ID]}
		if item.Invites == nil {
			item.Invites = []map[string]any{}
		}
		for _, name := range f.Members {
			item.Members = append(item.Members, map[string]string{"username": name, "role": "write"})
		}
		for _, name := range f.Readers {
			item.Members = append(item.Members, map[string]string{"username": name, "role": "read"})
		}
		list = append(list, item)
	}
	result := map[string]any{"canCreate": remaining > 0, "budgetGiB": budget, "remainingGiB": remaining, "items": list}
	return result, s.rootDetails(u.Name, list, result)
}

func (s *memberStore) createShared(u *memberUser, d map[string]any) (map[string]any, error) {
	_, remaining, e := s.sharedBudget(u)
	if e != nil {
		return nil, e
	}
	if remaining == 0 {
		return nil, sharedQuota
	}
	f := memberSpace{ID: "sh_" + memberRandomHex(12), Name: strings.TrimSpace(field(d, "name")), GiB: int64(memberNumber(d["gib"], 10240))}
	if f.GiB == 0 || f.GiB > remaining {
		return nil, sharedQuota
	}
	if !workspaceLabelValid(f.Name) {
		return nil, sharedName
	}
	if e = s.freshName(f.Name); e != nil {
		return nil, e
	}
	candidate := memberConfig{Owner: s.config.Owner, Spaces: append(slices.Clone(s.config.Spaces), f)}
	if candidate.plan() != nil {
		return nil, sharedName
	}
	owner := u
	if u.Name != s.config.Owner {
		owner, e = s.activeUser(s.config.Owner)
		if e != nil {
			return nil, e
		}
	}
	if _, e = s.db.Exec("INSERT INTO shared_roots(id,title,gib,owner_id,creator,creator_id,pending,delegated) VALUES(?,?,?,?,?,?,1,?)", f.ID, f.Name, f.GiB, owner.ID, u.Name, u.ID, u.Name != s.config.Owner); e != nil {
		return nil, e
	}
	if e = s.finishShared(); e != nil {
		return nil, e
	}
	return map[string]any{"id": f.ID, "name": f.Name, "quotaGiB": f.GiB}, nil
}

// Recover both additive mounts in order. If a delegated user PUT was
// interrupted, the usual pending row is resolved first by memberWithStore.
func (s *memberStore) finishShared() error {
	var f memberSpace
	var ownerID, creatorID int64
	var creator string
	e := s.db.QueryRow("SELECT id,title,gib,owner_id,creator,creator_id FROM shared_roots WHERE pending=1 LIMIT 1").Scan(&f.ID, &f.Name, &f.GiB, &ownerID, &creator, &creatorID)
	if errors.Is(e, sql.ErrNoRows) {
		return nil
	}
	if e != nil {
		return e
	}
	if !strings.HasPrefix(f.ID, "sh_") || !memberIDRE.MatchString(f.ID[3:]) || !workspaceLabelValid(f.Name) || !memberName.MatchString(creator) || ownerID <= 0 || creatorID <= 0 || f.GiB <= 0 || f.GiB > 10240 {
		return memberMismatch
	}
	for _, current := range s.config.Spaces {
		if current.ID == f.ID && (current.Name != f.Name || current.GiB != f.GiB) {
			return memberMismatch
		}
	}
	if e = s.mountForOwner(workspace{ownerID: ownerID}, []memberSpace{f}); e != nil {
		return e
	}
	if creator != s.config.Owner {
		u, err := s.activeUser(creator)
		if err != nil {
			return err
		}
		if creatorID != u.ID {
			return memberMismatch
		}
		grants := maps.Clone(s.config.users[creator])
		if grants[f.ID] != "write" {
			grants[f.ID] = "write"
			if e = s.storeMember(creator, grants, u); e != nil {
				return e
			}
		}
	}
	_, e = s.db.Exec("UPDATE shared_roots SET pending=0 WHERE id=?", f.ID)
	return e
}

func (s *memberStore) sharedMember(actor string, f memberSpace, d map[string]any) error {
	name := field(d, "username")
	if name == s.config.Owner {
		return memberOwnerProtected
	}
	if name == actor || (s.config.users[name][f.ID] == "" && actor != s.config.Owner) {
		return sharedDenied
	}
	role, ok := d["role"].(string)
	if !ok || role != "" && role != "read" && role != "write" {
		return memberBadGrants
	}
	current, e := s.activeUser(name)
	if e != nil {
		return e
	}
	g := maps.Clone(s.config.users[name])
	if g[f.ID] == role {
		return nil
	}
	var grouped bool
	if e = s.db.QueryRow("SELECT EXISTS(SELECT 1 FROM group_roles WHERE login=? AND folder=?)", name, f.ID).Scan(&grouped); e != nil {
		return e
	}
	if grouped {
		return memberError("Участник получает доступ через группу. Настроить права можно в разделе «Участники» у владельца диска.")
	}
	if role == "" {
		delete(g, f.ID)
	} else {
		g[f.ID] = role
	}
	return s.storeMember(name, g, current)
}
func (s *memberStore) revokeShared(folder, id string) error {
	var inv memberInvite
	if e := inv.scan(s.db.QueryRow("SELECT id,label,uses,used,expires,grants FROM invites WHERE id=?", id)); e != nil || len(inv.grants) != 1 || inv.grants[folder] == "" {
		return memberBadInvite
	}
	return s.revoke(id)
}

// A previous invitation must never restore a revoked role. Record every
// still-valid link for the affected folder before changing the DAV policy.
func (s *memberStore) recordReductions(tx *sql.Tx, name string, next memberGrants) error {
	if len(next) == 0 {
		if _, e := tx.Exec("DELETE FROM shared_permits WHERE login=?", name); e != nil {
			return e
		}
	}
	for key, role := range s.config.users[name] {
		if next[key] == role || next[key] == "write" {
			continue
		}
		if id, _ := workspaceField(key); id != "" {
			continue
		}
		if _, e := tx.Exec(`INSERT OR IGNORE INTO shared_exclusions(login,invite)
    SELECT ?, i.id FROM invites AS i, json_each(i.grants) AS j
    WHERE j.key=? AND i.revoked=0 AND i.used<i.uses`, name, key); e != nil {
			return e
		}
		if _, e := tx.Exec("UPDATE invites SET revoked=1 WHERE id IN (SELECT invite FROM shared_issued WHERE creator=? AND folder=?)", name, key); e != nil {
			return e
		}
		if _, e := tx.Exec("UPDATE shared_roots SET delegated=0 WHERE id=? AND creator=?", key, name); e != nil {
			return e
		}
	}
	return nil
}
func (s *memberStore) acceptShared(u *memberUser, token string) (map[string]any, error) {
	inv, e := s.lookupInvite(token, true)
	if e != nil {
		return nil, e
	}
	if inv.workspaceID() != "" {
		return nil, memberBadInvite
	}
	current := s.config.users[u.Name]
	g := maps.Clone(current)
	for id, role := range inv.grants {
		if g[id] != "write" {
			g[id] = role
		}
	}
	if maps.Equal(g, current) {
		return map[string]any{"ok": true, "already": true}, nil
	}
	var blocked bool
	if e = s.db.QueryRow("SELECT EXISTS(SELECT 1 FROM shared_exclusions WHERE login=? AND invite=?)", u.Name, inv.id).Scan(&blocked); e != nil {
		return nil, e
	}
	if blocked {
		return nil, sharedOldInvite
	}
	if inv.used >= inv.limit {
		return nil, memberBadInvite
	}
	if e = s.stageWithGroups(u.Name, g, u, inv, func(tx *sql.Tx) error {
		for folder, role := range inv.grants {
			if _, e := tx.Exec("UPDATE group_roles SET direct=? WHERE login=? AND folder=? AND direct!='write'", role, u.Name, folder); e != nil {
				return e
			}
		}
		return nil
	}); e != nil {
		return nil, e
	}
	return map[string]any{"ok": true, "already": false}, nil
}
