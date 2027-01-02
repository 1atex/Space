package main

import (
	"context"
	"database/sql"
	"net/http"
	"os"
	"path"
	"path/filepath"
	"slices"
	"strconv"
	"sync"
	"time"
)

// Delivery keeps a private copy. Source names are never local filesystem paths.
type deliveryItem struct {
	ID         string              `json:"id"`
	Path       string              `json:"path"`
	Name       string              `json:"name"`
	Sender     string              `json:"sender"`
	Created    int64               `json:"created"`
	Expires    int64               `json:"expires"`
	Status     string              `json:"status"`
	Size       int64               `json:"size"`
	Files      int                 `json:"files"`
	SHA256     string              `json:"sha256"`
	Recipients []deliveryRecipient `json:"recipients"`
	scope      string
	reserved   int64
}
type deliveryRecipient struct {
	Username    string `json:"username"`
	Revoked     bool   `json:"revoked,omitempty"`
	Transferred int64  `json:"transferred"`
	Downloaded  int64  `json:"downloaded"`
	Confirmed   int64  `json:"confirmed"`
}
type deliveryStore struct {
	wg               sync.WaitGroup
	mu               sync.Mutex
	db               *sql.DB
	dir              string
	capacity, budget int64
	jobs             map[string]context.CancelFunc
}

var deliveries = &deliveryStore{}
var deliveryReaders = make(chan struct{}, 48)
var deliverySpace = problem{507, "В Veldisk Delivery недостаточно места."}
var deliveryGone = problem{410, "Отправка недоступна или срок её действия истёк."}

func (s *deliveryStore) open(create bool) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.db != nil {
		return nil
	}
	dir := filepath.Join(env("SPACE_SPOOL", "/spool"), "delivery")
	filename := filepath.Join(dir, "index.sqlite3")
	if !create {
		if _, err := os.Stat(filename); os.IsNotExist(err) {
			return nil
		}
	}
	if err := os.MkdirAll(dir, 0700); err != nil {
		return err
	}
	db, err := sql.Open("sqlite", filename)
	if err != nil {
		return err
	}
	db.SetMaxOpenConns(1)
	_, err = db.Exec(`PRAGMA busy_timeout=2000;
 PRAGMA foreign_keys=ON;
 PRAGMA secure_delete=ON;
 CREATE TABLE IF NOT EXISTS packages(
 id TEXT PRIMARY KEY, sender TEXT NOT NULL, scope TEXT NOT NULL, path TEXT NOT NULL,
 created INTEGER NOT NULL, expires INTEGER NOT NULL, status TEXT NOT NULL,
 size INTEGER NOT NULL DEFAULT 0, files INTEGER NOT NULL DEFAULT 0, sha TEXT NOT NULL DEFAULT '',
 reserved INTEGER NOT NULL DEFAULT 0);
 CREATE TABLE IF NOT EXISTS recipients(
 id TEXT NOT NULL REFERENCES packages(id) ON DELETE CASCADE,
 username TEXT NOT NULL, transferred INTEGER NOT NULL DEFAULT 0, downloaded INTEGER NOT NULL DEFAULT 0,
 confirmed INTEGER NOT NULL DEFAULT 0, spans TEXT NOT NULL DEFAULT '[]',PRIMARY KEY(id,username));
 CREATE TABLE IF NOT EXISTS withdrawals(id TEXT NOT NULL,username TEXT NOT NULL,
 PRIMARY KEY(id,username),FOREIGN KEY(id,username) REFERENCES recipients(id,username) ON DELETE CASCADE);
 CREATE INDEX IF NOT EXISTS packages_sender ON packages(sender,created);
 CREATE INDEX IF NOT EXISTS recipients_user ON recipients(username,id);
 UPDATE packages SET status='failed' WHERE status='preparing'`)
	if err != nil {
		db.Close()
		return err
	}
	s.db, s.dir, s.jobs = db, dir, make(map[string]context.CancelFunc)
	s.capacity, _ = strconv.ParseInt(env("SPACE_DELIVERY_MAX_BYTES", "137438953472"), 10, 64)
	s.budget, _ = strconv.ParseInt(env("SPACE_DELIVERY_USER_BYTES", "103079215104"), 10, 64)
	if s.capacity > 1<<55 || s.budget > 1<<55 {
		s.capacity = 0
	}
	return nil
}

func (s *deliveryStore) file(id, ext string) string { return filepath.Join(s.dir, id+ext) }
func (s *deliveryStore) discard(id string) error {
	if !digestPattern.MatchString(id) {
		return bad
	}
	for _, ext := range []string{".part", ".zip", ".json"} {
		if err := os.Remove(s.file(id, ext)); err != nil && !os.IsNotExist(err) {
			return err
		}
	}
	_, err := s.db.Exec("UPDATE packages SET reserved=0 WHERE id=?", id)
	return err
}
func (s *deliveryStore) cleanup(now time.Time) error {
	if err := s.open(false); err != nil {
		return err
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.db == nil {
		return nil
	}
	if _, err := s.db.Exec("UPDATE packages SET status='expired' WHERE expires<=? AND status IN ('preparing','ready')", now.UnixMilli()); err != nil {
		return err
	}
	rows, err := s.db.Query("SELECT id FROM packages WHERE status IN ('failed','expired','revoked') AND reserved>0 LIMIT 256")
	if err != nil {
		return err
	}
	var ids []string
	for rows.Next() {
		var id string
		if err = rows.Scan(&id); err != nil {
			rows.Close()
			return err
		}
		ids = append(ids, id)
	}
	rows.Close()
	if err = rows.Err(); err != nil {
		return err
	}
	for _, id := range ids {
		if cancel := s.jobs[id]; cancel != nil {
			cancel()
			continue
		}
		if err = s.discard(id); err != nil {
			return err
		}
	}
	_, err = s.db.Exec("DELETE FROM packages WHERE status NOT IN ('ready','preparing') AND reserved=0 AND (expires<? OR (status IN ('failed','revoked') AND created<?))", now.Add(-24*time.Hour).UnixMilli(), now.Add(-24*time.Hour).UnixMilli())
	return err
}

func deliveryMembers(d map[string]any) ([]string, error) {
	raw, ok := d["members"].([]any)
	if !ok || len(raw) < 1 || len(raw) > 200 {
		return nil, bad
	}
	members := make([]string, len(raw))
	for i, value := range raw {
		name, _ := value.(string)
		if !loginRE.MatchString(name) {
			return nil, bad
		}
		members[i] = name
	}
	slices.Sort(members)
	if len(slices.Compact(members)) != len(members) {
		return nil, bad
	}
	return members, nil
}

func (s *deliveryStore) create(r *http.Request, c credentials, d map[string]any) (string, error) {
	p := field(d, "path")
	days, _ := d["days"].(float64)
	if !validPath(p, false) || p == "/" || liveHidden(p) || !validSendName(path.Base(p)) || days != 1 && days != 7 && days != 30 {
		return "", bad
	}
	users, err := deliveryMembers(d)
	if err != nil {
		return "", err
	}
	scope, _, err := (&readyBatch{Path: p, Members: users}).access(c.u)
	if err != nil {
		return "", err
	}
	if s.capacity <= 0 || s.budget <= 0 {
		return "", denied
	}
	// Acquire the source subtree before acknowledging the request. Unrelated paths
	// remain writable. Only enumeration runs under this lock, not the ZIP copy.
	unlock, err := historyReadLock(r.Context(), p)
	if err != nil {
		return "", err
	}
	now := time.Now()
	v := deliveryItem{ID: token(), Path: p, Name: path.Base(p), Sender: c.u, scope: scope, Created: now.UnixMilli(), Expires: now.Add(time.Duration(days) * 24 * time.Hour).UnixMilli(), Status: "preparing"}
	ctx, cancel := context.WithTimeout(context.Background(), 12*time.Hour)
	if err = s.insert(v, users, cancel); err != nil {
		unlock()
		cancel()
		return "", err
	}
	job, _ := http.NewRequestWithContext(ctx, "GET", "http://localhost/", nil)
	job.Header.Set("X-Real-IP", clientIP(r))
	s.wg.Add(1)
	go s.build(job, c, v, users, unlock)
	return v.ID, nil
}
func (s *deliveryStore) insert(v deliveryItem, members []string, cancel context.CancelFunc) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	if len(s.jobs) >= 2 {
		return slow
	}
	tx, err := s.db.Begin()
	if err != nil {
		return err
	}
	defer tx.Rollback()
	var total, own int
	if err = tx.QueryRow("SELECT COUNT(*),coalesce(sum(sender=?),0) FROM packages", v.Sender).Scan(&total, &own); err != nil {
		return err
	}
	if total >= 1024 || own >= 128 {
		return slow
	}
	if _, err = tx.Exec("INSERT INTO packages(id,sender,scope,path,created,expires,status) VALUES (?,?,?,?,?,?,?)", v.ID, v.Sender, v.scope, v.Path, v.Created, v.Expires, v.Status); err != nil {
		return err
	}
	for _, u := range members {
		if _, err = tx.Exec("INSERT INTO recipients(id,username) VALUES(?,?)", v.ID, u); err != nil {
			return err
		}
	}
	if err = tx.Commit(); err != nil {
		return err
	}
	s.jobs[v.ID] = cancel
	return nil
}

func (v *deliveryItem) granted(cfg *memberConfig, user string) bool {
	return cfg.users[v.Sender][v.scope] == "write" && cfg.users[user][v.scope] != ""
}

// Regranting a folder must not reissue deliveries sent to an earlier account.
// Keep the receipt visible to the sender, even after the recipient left.
func (s *deliveryStore) withdraw(removed map[noticeGrant]string, demoted []noticeGrant) error {
	if len(removed)+len(demoted) == 0 {
		return nil
	}
	if err := s.open(false); err != nil {
		return err
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.db == nil {
		return nil
	}
	tx, err := s.db.Begin()
	if err != nil {
		return err
	}
	defer tx.Rollback()
	for k, role := range removed {
		if role == "write" {
			demoted = append(demoted, k)
		}
		if _, err = tx.Exec(`INSERT OR IGNORE INTO withdrawals
 SELECT r.id,r.username FROM recipients r JOIN packages p ON p.id=r.id WHERE r.username=? AND p.scope=?`, k.user, k.space); err != nil {
			return err
		}
	}
	for _, k := range demoted {
		if _, err = tx.Exec("UPDATE packages SET status='revoked' WHERE sender=? AND scope=? AND status IN ('preparing','ready')", k.user, k.space); err != nil {
			return err
		}
	}
	return tx.Commit()
}

// A recipient sees only their own receipt. A removed folder grant immediately
// hides delivery metadata and is also rechecked while streaming the archive.
func (s *deliveryStore) list(user, id string) ([]deliveryItem, error) {
	cfg, err := memberReadConfig()
	if err != nil {
		return nil, err
	}
	// Drive the inbox from recipients_user and the outbox from packages_sender.
	// Never scan other people's receipts during a list refresh or a range request.
	query := `SELECT p.id,p.sender,p.scope,p.path,p.created,p.expires,p.status,p.size,p.files,p.sha,r.username,r.transferred,r.downloaded,r.confirmed,b.id IS NOT NULL
 FROM packages p JOIN recipients r ON p.id=r.id LEFT JOIN withdrawals b ON b.id=r.id AND b.username=r.username
 WHERE `
	condition := ""
	args := []any{user, user}
	if id != "" {
		condition = " AND p.id=?3"
		args = append(args, id)
	}
	rows, err := s.db.Query(query+"p.sender=?1"+condition+" UNION ALL "+query+"r.username=?2 AND b.id IS NULL"+condition+
		" ORDER BY p.created DESC,p.id,r.username", args...)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	now := time.Now().UnixMilli()
	result := []deliveryItem{}
	for rows.Next() {
		var v deliveryItem
		var u deliveryRecipient
		if err = rows.Scan(&v.ID, &v.Sender, &v.scope, &v.Path, &v.Created, &v.Expires, &v.Status, &v.Size, &v.Files, &v.SHA256, &u.Username, &u.Transferred, &u.Downloaded, &u.Confirmed, &u.Revoked); err != nil {
			return nil, err
		}
		if !v.granted(cfg, user) {
			continue
		}
		if len(result) == 0 || result[len(result)-1].ID != v.ID {
			v.Name = path.Base(v.Path)
			if v.Expires <= now && v.Status == "ready" {
				v.Status = "expired"
			}
			result = append(result, v)
		}
		item := &result[len(result)-1]
		item.Recipients = append(item.Recipients, u)
	}
	return result, rows.Err()
}
func (s *deliveryStore) lookup(user, id string) (deliveryItem, error) {
	if !digestPattern.MatchString(id) {
		return deliveryItem{}, bad
	}
	list, err := s.list(user, id)
	if err != nil {
		return deliveryItem{}, err
	}
	if len(list) != 1 {
		return deliveryItem{}, denied
	}
	return list[0], nil
}
func (s *deliveryStore) change(user, id, op string) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	v, err := s.lookup(user, id)
	if err != nil {
		return err
	}
	switch op {
	case "delivery-revoke":
		if v.Sender != user {
			return denied
		}
		if _, err = s.db.Exec("UPDATE packages SET status='revoked' WHERE id=?", id); err != nil {
			return err
		}
		if cancel := s.jobs[id]; cancel != nil {
			cancel()
		} else {
			err = s.discard(id)
		}
	case "delivery-confirm":
		if v.Sender == user {
			return denied
		}
		if v.Status != "ready" {
			return deliveryGone
		}
		if v.Recipients[0].Downloaded == 0 {
			return upstreamError(409)
		}
		_, err = s.db.Exec("UPDATE recipients SET confirmed=? WHERE id=? AND username=? AND confirmed=0", time.Now().UnixMilli(), id, user)
	}
	return err
}
func deliveryAPI(w http.ResponseWriter, r *http.Request, c credentials, op string, d map[string]any) error {
	s := deliveries
	w.Header().Set("Cache-Control", "private, no-store")
	if err := s.open(true); err != nil {
		return err
	}
	switch {
	case r.Method == "POST" && op == "delivery-create":
		if limited("delivery-create:"+c.u, 20) {
			return slow
		}
		id, err := s.create(r, c, d)
		if err != nil {
			return err
		}
		respond(w, 200, map[string]string{"id": id})
	case r.Method == "GET" && op == "deliveries":
		items, err := s.list(c.u, "")
		if err != nil {
			return err
		}
		respond(w, 200, map[string]any{"items": items})
	case r.Method == "GET" && (op == "delivery-download" || op == "delivery-manifest"):
		return s.serve(w, r, c, op == "delivery-manifest")
	case r.Method == "POST" && (op == "delivery-confirm" || op == "delivery-revoke"):
		if err := s.change(c.u, field(d, "id"), op); err != nil {
			return err
		}
		changed()
		respond(w, 200, map[string]bool{"ok": true})
	default:
		return bad
	}
	return nil
}
