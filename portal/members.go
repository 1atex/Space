package main

import (
	"crypto/rand"
	"crypto/sha256"
	"database/sql"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"math"
	"os"
	"regexp"
	"strings"
	"sync"
	"time"

	_ "modernc.org/sqlite"
)

// Keep the on-disk contract of the original portal. The lock also serializes
// the CLI and spans the gap between a durable intent and its REST side effects.
const memberSchema = `
PRAGMA synchronous=FULL;
PRAGMA busy_timeout=15000;
CREATE TABLE IF NOT EXISTS invites (
 id TEXT PRIMARY KEY, digest BLOB UNIQUE NOT NULL, label TEXT NOT NULL,
 uses INTEGER NOT NULL CHECK(uses BETWEEN 1 AND 1000),
 used INTEGER NOT NULL DEFAULT 0 CHECK(used BETWEEN 0 AND uses),
 expires INTEGER NOT NULL, grants TEXT NOT NULL, revoked INTEGER DEFAULT 0
);
CREATE TABLE IF NOT EXISTS taken (login TEXT PRIMARY KEY);
CREATE TABLE IF NOT EXISTS accepted_invitations (
 invite TEXT NOT NULL, login TEXT NOT NULL, PRIMARY KEY(invite,login)
);
CREATE TABLE IF NOT EXISTS pending (
 singleton INTEGER PRIMARY KEY CHECK(singleton=1), login TEXT NOT NULL,
 grants TEXT NOT NULL, invite TEXT, stamp TEXT, account_id INTEGER
); `

const memberDBPath = "secrets/invites.sqlite3"

var (
	memberMutex   sync.Mutex
	memberTokenRE = regexp.MustCompile("^[A-Za-z0-9_-]{43}$")
	memberIDRE    = regexp.MustCompile("^[a-f0-9]{24}$")
)

type memberStore struct {
	db     *sql.DB
	config *memberConfig
	admin  *memberAdmin
	// Scoped to a single group mutation under the membership lock.
	checkedFolders map[string]bool
}

func (s *memberStore) authenticate() error {
	if s.admin != nil {
		return nil
	}
	a, err := memberLogin()
	if err == nil {
		s.admin = a
	}
	return err
}

func memberWithStore(fn func(*memberStore) (map[string]any, error)) (map[string]any, error) {
	memberMutex.Lock()
	defer memberMutex.Unlock()
	lock, err := os.OpenFile("secrets/membership.lock", os.O_CREATE|os.O_RDWR, 0600)
	if err != nil {
		return nil, err
	}
	defer lock.Close()
	if err = memberLock(lock); err != nil {
		return nil, err
	}
	file, err := os.OpenFile(memberDBPath, os.O_CREATE|os.O_RDWR, 0600)
	if err != nil {
		return nil, err
	}
	err = file.Chmod(0600)
	if closeErr := file.Close(); err == nil {
		err = closeErr
	}
	if err != nil {
		return nil, err
	}
	db, err := sql.Open("sqlite", memberDBPath)
	if err != nil {
		return nil, err
	}
	defer db.Close()
	db.SetMaxOpenConns(1)
	if _, err = db.Exec(memberSchema + workspaceSchema + sharedSchema + groupSchema + rootSchema); err != nil {
		return nil, err
	}
	cfg, err := memberReadConfig()
	if err != nil {
		return nil, err
	}
	s := &memberStore{db: db, config: cfg}
	defer func() {
		if s.admin != nil {
			s.admin.logout()
		}
	}()
	if err = s.recoverRoot(); err != nil {
		return nil, err
	}
	if err = s.finishWorkspace(); err != nil {
		return nil, err
	}
	if _, err = s.finish(); err != nil {
		return nil, err
	}
	if err = s.finishShared(); err != nil {
		return nil, err
	}
	if err = s.finishGroups(); err != nil {
		return nil, err
	}
	return fn(s)
}

func (s *memberStore) transaction(do func(*sql.Tx) error) error {
	tx, err := s.db.Begin()
	if err != nil {
		return err
	}
	defer tx.Rollback()
	if err = do(tx); err != nil {
		return err
	}
	return tx.Commit()
}

type memberInvite struct {
	id, label   string
	limit, used int
	expires     int64
	grantsRaw   string
	grants      memberGrants
}

func (r *memberInvite) scan(row interface{ Scan(...any) error }) error {
	if err := row.Scan(&r.id, &r.label, &r.limit, &r.used, &r.expires, &r.grantsRaw); err != nil {
		return err
	}
	return json.Unmarshal([]byte(r.grantsRaw), &r.grants)
}

func (r *memberInvite) workspaceID() string {
	if len(r.grants) == 1 {
		for key, role := range r.grants {
			if id, kind := workspaceField(key); kind == "ready" && role == "read" {
				return id
			}
		}
	}
	return ""
}

func (s *memberStore) allInvites() ([]map[string]any, error) {
	rows, err := s.db.Query("SELECT id,label,uses,used,expires,grants FROM invites WHERE revoked=0 ORDER BY rowid DESC")
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	items := []map[string]any{}
	for rows.Next() {
		var r memberInvite
		if err = r.scan(rows); err != nil {
			return nil, err
		}
		items = append(items, map[string]any{"id": r.id, "workspaceId": r.workspaceID(), "label": r.label, "limit": r.limit, "used": r.used, "expiresAt": r.expires, "grants": r.grants})
	}
	return items, rows.Err()
}

func people() (map[string]any, error) {
	return memberSafe(memberWithStore(func(s *memberStore) (map[string]any, error) {
		if err := s.authenticate(); err != nil {
			return nil, err
		}
		members, err := s.admin.list(s.config)
		if err != nil {
			return nil, err
		}
		invites, err := s.allInvites()
		if err != nil {
			return nil, err
		}
		if err = s.addSharedPermits(members); err != nil {
			return nil, err
		}
		if err = s.describeGroups(members); err != nil {
			return nil, err
		}
		// The owner view alone can correlate an invitation with a member.
		byID := make(map[string]map[string]any, len(invites))
		for _, v := range invites {
			byID[field(v, "id")] = v
		}
		rows, e := s.db.Query("SELECT a.invite,a.login FROM accepted_invitations a JOIN invites i ON a.invite=i.id WHERE i.revoked=0 ORDER BY a.login")
		if e != nil {
			return nil, e
		}
		defer rows.Close()
		for rows.Next() {
			var id, login string
			if e = rows.Scan(&id, &login); e != nil {
				return nil, e
			}
			if v := byID[id]; v != nil {
				users, _ := v["accepted"].([]string)
				v["accepted"] = append(users, login)
			}
		}
		return map[string]any{"members": members, "invites": invites}, rows.Err()
	}))
}

func (s *memberStore) lookup(token string) (*memberInvite, error) {
	return s.lookupInvite(token, false)
}
func (s *memberStore) lookupInvite(token string, includeFull bool) (*memberInvite, error) {
	if !memberTokenRE.MatchString(token) {
		return nil, memberBadInvite
	}
	sum := sha256.Sum256([]byte(token))
	var r memberInvite
	err := r.scan(s.db.QueryRow(`SELECT id,label,uses,used,expires,grants FROM invites
   WHERE digest=? AND revoked=0 AND expires>? AND (used<uses OR ?)`, sum[:], time.Now().UnixMilli(), includeFull))
	if errors.Is(err, sql.ErrNoRows) {
		return nil, memberBadInvite
	}
	if err != nil {
		return nil, err
	}
	for k := range r.grants {
		if id, _ := workspaceField(k); id != "" && r.workspaceID() != id {
			return nil, memberBadInvite
		}
	}
	return &r, s.config.validate(r.grants, false)
}

func memberRandomHex(n int) string {
	b := make([]byte, n)
	rand.Read(b)
	return hex.EncodeToString(b)
}

func memberNumber(value any, maxN int) int {
	switch n := value.(type) {
	case int:
		if n > 0 && n <= maxN {
			return n
		}
	case float64:
		if n >= 1 && n <= float64(maxN) && n == math.Trunc(n) {
			return int(n)
		}
	}
	return 0
}

func (s *memberStore) create(data map[string]any) (map[string]any, error) {
	return s.createFor(data, "")
}

func (s *memberStore) createFor(data map[string]any, creator string) (map[string]any, error) {
	limit, days := memberNumber(data["limit"], 1000), memberNumber(data["days"], 30)
	if limit == 0 {
		return nil, memberError("Количество участников от 1 до 1000.")
	}
	if days == 0 {
		return nil, memberError("Срок от 1 до 30 дней.")
	}
	label, _ := data["label"].(string)
	if !memberPrintable(strings.TrimSpace(label), 1, 100) || strings.IndexAny(label, "\r\n\v\f\t") >= 0 {
		return nil, memberError("Введите название приглашения длиной до 100 символов.")
	}
	var grants memberGrants
	if id, has := data["workspaceId"]; has && id != "" {
		if data["grants"] != nil {
			return nil, memberBadGrants
		}
		w, err := s.workspace(field(data, "workspaceId"))
		if err != nil {
			return nil, err
		}
		grants = memberGrants{w.ReadyID: "read"}
	} else {
		var err error
		grants, err = s.config.parseGrants(data["grants"], false)
		if err != nil {
			return nil, err
		}
		for k := range grants {
			if wid, _ := workspaceField(k); wid != "" {
				return nil, memberBadGrants
			}
		}
	}
	encoded, err := json.Marshal(grants)
	if err != nil {
		return nil, err
	}
	b := make([]byte, 32)
	rand.Read(b)
	token, id := base64.RawURLEncoding.EncodeToString(b), memberRandomHex(12)
	digest := sha256.Sum256([]byte(token))
	expires := time.Now().Add(time.Duration(days) * 24 * time.Hour).UnixMilli()
	err = s.transaction(func(tx *sql.Tx) error {
		_, e := tx.Exec("INSERT INTO invites(id,digest,label,uses,expires,grants) VALUES(?,?,?,?,?,?)",
			id, digest[:], strings.TrimSpace(label), limit, expires, string(encoded))
		if e != nil || creator == "" || creator == s.config.Owner {
			return e
		}
		for folder := range grants {
			if _, e = tx.Exec("INSERT INTO shared_issued(invite,creator,folder) VALUES(?,?,?)", id, creator, folder); e != nil {
				return e
			}
		}
		return nil
	})
	if err != nil {
		return nil, err
	}
	return map[string]any{"id": id, "token": token}, nil
}

func (s *memberStore) inspect(token string) (map[string]any, error) {
	r, err := s.lookup(token)
	if err != nil {
		return nil, err
	}
	folders := []map[string]any{}
	for _, f := range s.config.Spaces {
		if role := r.grants[f.ID]; role != "" {
			folders = append(folders, map[string]any{"name": f.Name, "role": role})
		}
	}
	res := map[string]any{"label": r.label, "remaining": r.limit - r.used, "expiresAt": r.expires, "folders": folders}
	if id := r.workspaceID(); id != "" {
		w, err := s.workspace(id)
		if err != nil {
			return nil, err
		}
		res["workspaceId"] = w.ID
		res["workspaceName"] = w.Name
		res["folders"] = []map[string]any{{"name": "Готовое", "role": "read"}, {"name": "Мои исходники", "role": "write"}}
	}
	return res, nil
}

func (s *memberStore) revoke(id string) error {
	if !memberIDRE.MatchString(id) {
		return memberBadInvite
	}
	r, err := s.db.Exec("UPDATE invites SET revoked=1 WHERE id=?", id)
	if err != nil {
		return err
	}
	if count, err := r.RowsAffected(); err != nil || count != 1 {
		return memberBadInvite
	}
	return nil
}

// finish is idempotent. A slot and the pending row are committed before POST.
// Only a matching temporary marker permits activation. A missing or unrelated
// user returns the slot. Neither the password nor the invitation token is logged.
func (s *memberStore) finish() (bool, error) {
	var name, raw string
	var invite, stamp sql.NullString
	var account sql.NullInt64
	err := s.db.QueryRow("SELECT login,grants,invite,stamp,account_id FROM pending WHERE singleton=1").Scan(&name, &raw, &invite, &stamp, &account)
	if errors.Is(err, sql.ErrNoRows) {
		return false, nil
	}
	if err != nil {
		return false, err
	}
	if !memberName.MatchString(name) || name == s.config.Owner {
		return false, memberMismatch
	}
	if err = s.authenticate(); err != nil {
		return false, err
	}
	current, err := s.admin.user(name)
	if err != nil {
		return false, err
	}
	if invite.Valid && !account.Valid {
		if !stamp.Valid || stamp.String == "" {
			return false, memberMismatch
		}
		if current == nil || current.Description != stamp.String {
			return false, s.transaction(func(tx *sql.Tx) error {
				if _, err := tx.Exec("UPDATE invites SET used=used-1 WHERE id=?", invite.String); err != nil {
					return err
				}
				_, err := tx.Exec("DELETE FROM pending WHERE singleton=1")
				return err
			})
		}
		if current.ID <= 0 {
			return false, memberMismatch
		}
		if _, err = s.db.Exec("UPDATE pending SET account_id=? WHERE singleton=1", current.ID); err != nil {
			return false, err
		}
	} else if current == nil || !account.Valid || account.Int64 <= 0 || current.ID != account.Int64 {
		return false, memberMismatch
	}
	if !current.managed(name, stamp.String) {
		return false, memberMismatch
	}
	var grants memberGrants
	if err = json.Unmarshal([]byte(raw), &grants); err != nil {
		return false, err
	}
	if err = s.completeGrants(name, current.ID, grants); err != nil {
		return false, err
	}
	if err = s.config.change(name, grants); err != nil {
		return false, err
	}
	expected := memberExpected(s.config, name, grants, current.Filters.Web)
	if current.Description != memberMark() || !current.same(expected) {
		body, err := memberBody(name, expected, current)
		if err != nil {
			return false, err
		}
		if err = s.admin.request("PUT", "/users/"+name+"?disconnect=1", body, nil, false); err != nil {
			return false, err
		}
	}
	if err = s.config.save(); err != nil {
		return false, err
	}
	err = s.transaction(func(tx *sql.Tx) error {
		if invite.Valid {
			if _, err := tx.Exec("INSERT OR IGNORE INTO accepted_invitations(invite,login) VALUES(?,?)", invite.String, name); err != nil {
				return err
			}
		}
		if _, err := tx.Exec("INSERT OR IGNORE INTO taken(login) VALUES(?)", name); err != nil {
			return err
		}
		_, err := tx.Exec("DELETE FROM pending WHERE singleton=1")
		return err
	})
	return err == nil, err
}

func validMemberPassword(name, password string) bool {
	return !(!memberPrintable(password, 12, 128) || strings.TrimSpace(password) != password ||
		strings.HasPrefix(password, "$") || strings.HasPrefix(password, "{") || strings.EqualFold(name, password))
}

func (s *memberStore) join(token, name, password string) (map[string]any, error) {
	if !memberName.MatchString(name) {
		return nil, memberBadName
	}
	if !validMemberPassword(name, password) {
		return nil, memberError("Пароль должен содержать 12–128 символов, без пробелов по краям и без $ или { в начале.")
	}
	r, err := s.lookup(token)
	if err != nil {
		return nil, err
	}
	if s.config.users[name] != nil || name == memberAdminName() {
		return nil, memberOccupied
	}
	var taken bool
	if err = s.db.QueryRow("SELECT EXISTS(SELECT 1 FROM taken WHERE login=?)", name).Scan(&taken); err != nil {
		return nil, err
	}
	if taken {
		return nil, memberOccupied
	}
	if err = s.authenticate(); err != nil {
		return nil, err
	}
	actual, err := s.admin.user(name)
	if err != nil {
		return nil, err
	}
	if actual != nil {
		return nil, memberOccupied
	}
	if id := r.workspaceID(); id != "" {
		w, err := s.workspace(id)
		if err != nil {
			return nil, err
		}
		f := w.personal(name)
		if err = s.checkReserved(f.Name, false); err != nil {
			return nil, err
		}
		for _, existing := range s.config.Spaces {
			if existing.ID == f.ID || strings.EqualFold(existing.Name, f.Name) {
				return nil, memberOccupied
			}
		}
	}
	for key := range r.grants {
		if _, err = s.admin.folder(key); err != nil {
			return nil, err
		}
	}
	stamp := "Space pending " + memberRandomHex(16)
	staged, err := memberBody(name, memberExpected(s.config, name, nil, nil), nil)
	if err != nil {
		return nil, err
	}
	staged["description"] = stamp
	staged["password"] = password
	err = s.transaction(func(tx *sql.Tx) error {
		result, err := tx.Exec("UPDATE invites SET used=used+1 WHERE id=? AND revoked=0 AND expires>? AND used<uses", r.id, time.Now().UnixMilli())
		if err != nil {
			return err
		}
		if count, err := result.RowsAffected(); err != nil || count != 1 {
			return memberBadInvite
		}
		_, err = tx.Exec("INSERT INTO pending(singleton,login,grants,invite,stamp) VALUES(1,?,?,?,?)", name, r.grantsRaw, r.id, stamp)
		return err
	})
	if err != nil {
		return nil, err
	}
	// A transport failure may mean that POST succeeded. Always check the marker
	// via a separate GET, never retry POST and never replace an existing password.
	postErr := s.admin.request("POST", "/users", staged, nil, false)
	ok, err := s.finish()
	if err != nil {
		return nil, err
	}
	if !ok {
		if postErr != nil {
			return nil, memberError("Не удалось создать аккаунт. Проверьте логин и пароль.")
		}
		return nil, memberOccupied
	}
	return s.admin.details(s.config, name)
}

func (s *memberStore) setMember(name string, input any, disable bool, revision string) error {
	if !memberName.MatchString(name) {
		return memberBadName
	}
	if name == s.config.Owner {
		return memberOwnerProtected
	}
	if s.config.users[name] == nil {
		return memberMissing
	}
	grants, err := s.config.parseGrants(input, true)
	if err != nil {
		return err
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
	if disable && len(grants) > 0 {
		return memberBadGrants
	}
	for key := range grants {
		if id, _ := workspaceField(key); id != "" {
			return memberBadGrants
		}
	}
	if !disable {
		for key, role := range s.config.users[name] {
			if id, _ := workspaceField(key); id != "" {
				grants[key] = role
			}
		}
	}
	return s.setIndividual(name, grants, current, disable, revision)
}
func (s *memberStore) storeMember(name string, grants memberGrants, current *memberUser) error {
	return s.stageMember(name, grants, current, nil)
}
func (s *memberStore) stageMember(name string, grants memberGrants, current *memberUser, invite *memberInvite) error {
	return s.stageWithGroups(name, grants, current, invite, nil)
}
func (s *memberStore) stageWithGroups(name string, grants memberGrants, current *memberUser, invite *memberInvite, before func(*sql.Tx) error) error {
	if err := s.checkGrantFolders(grants); err != nil {
		return err
	}
	encoded, err := json.Marshal(grants)
	if err != nil {
		return err
	}
	err = s.transaction(func(tx *sql.Tx) error {
		var inv any
		if before != nil {
			if e := before(tx); e != nil {
				return e
			}
		}
		if err := s.recordReductions(tx, name, grants); err != nil {
			return err
		}
		if invite != nil {
			ok, e := tx.Exec("UPDATE invites SET used=used+1 WHERE id=? AND revoked=0 AND expires>? AND used<uses", invite.id, time.Now().UnixMilli())
			if e != nil {
				return e
			}
			if n, e := ok.RowsAffected(); e != nil || n != 1 {
				return memberBadInvite
			}
			inv = invite.id
		}
		_, e := tx.Exec("INSERT INTO pending(singleton,login,grants,account_id,invite) VALUES(1,?,?,?,?)", name, string(encoded), current.ID, inv)
		return e
	})
	if err != nil {
		return err
	}
	_, err = s.finish()
	return err
}

func membership(action string, data map[string]any) (map[string]any, error) {
	return memberSafe(memberWithStore(func(s *memberStore) (map[string]any, error) {
		token, _ := data["token"].(string)
		name, _ := data["username"].(string)
		switch action {
		case "invite":
			return s.create(data)
		case "revoke":
			id, _ := data["id"].(string)
			return map[string]any{"ok": true}, s.revoke(id)
		case "inspect":
			return s.inspect(token)
		case "join":
			password, _ := data["password"].(string)
			return s.join(token, name, password)
		case "member":
			disable, _ := data["disable"].(bool)
			return map[string]any{"ok": true}, s.setMember(name, data["grants"], disable, field(data, "groupRev"))
		case "workspaces":
			list, err := s.workspaces("pending=0")
			return map[string]any{"items": list}, err
		case "workspace-create":
			return s.createWorkspace(data)
		case "workspace-accept":
			return s.acceptWorkspace(token, name)
		case "workspace-member":
			return map[string]any{"ok": true}, s.workspaceMember(data)
		default:
			return nil, memberError("Неизвестное действие.")
		}
	}))
}
