package main

import (
	"database/sql"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"sync"
	"time"
	"unicode"
	"unicode/utf8"
)

// Upload tokens are bearer capabilities. Only the owner can enumerate them.
// No recipient account, DAV password or local path is stored in this database.
type dropStore struct {
	mu       sync.Mutex
	commit   sync.RWMutex // serialize revocation with the final MOVE (never with a body upload)
	db       *sql.DB
	dir      string
	capacity int64
	inbox    func(string) (memberSpace, error)
	workers  chan struct{}
	parts    chan struct{}
	lanes    [64]sync.Mutex
}

var guestDrops = &dropStore{}
var dropBuffers = sync.Pool{New: func() any { return new([128 << 10]byte) }}
var dropID = regexp.MustCompile("^[a-f0-9]{64}$")
var dropGone = problem{410, "Приём файлов закрыт. Попросите новую ссылку."}
var dropFull = problem{507, "Не хватает места для этого файла. Свяжитесь с организатором."}
var dropPending = problem{409, "Проверьте размер файла и повторите отправку."}
var dropFailed = problem{503, "Не удалось сохранить файл. Повторите отправку позже."}

func (s *dropStore) open(create bool) (*sql.DB, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.db != nil {
		return s.db, nil
	}
	dbfile := "secrets/drops.sqlite3"
	if !create {
		if _, e := os.Stat(dbfile); os.IsNotExist(e) {
			return nil, dropGone
		}
	}
	if s.dir == "" {
		s.dir = filepath.Join(env("SPACE_SPOOL", "/spool"), "drop")
	}
	if s.inbox == nil {
		s.inbox = workspaceInbox
	}
	s.capacity, _ = strconv.ParseInt(env("SPACE_SPOOL_MAX_BYTES", "137438953472"), 10, 64)
	if s.capacity <= 0 || s.capacity > 1<<55 {
		return nil, dropFull
	}
	if e := os.MkdirAll(s.dir, 0700); e != nil {
		return nil, e
	}
	if fi, e := os.Lstat(s.dir); e != nil || !fi.IsDir() {
		return nil, dropFailed
	}
	f, e := os.OpenFile(dbfile, os.O_CREATE|os.O_RDWR, 0600)
	if e != nil {
		return nil, e
	}
	if e = f.Close(); e != nil {
		return nil, e
	}
	db, e := sql.Open("sqlite", dbfile)
	if e != nil {
		return nil, e
	}
	db.SetMaxOpenConns(1)
	// A crash during MOVE is ambiguous. Never retry a possible publication or
	// free that reservation as if the operation definitely failed.
	if _, e = db.Exec(`PRAGMA busy_timeout=3000; PRAGMA secure_delete=ON;
 CREATE TABLE IF NOT EXISTS links(id TEXT PRIMARY KEY, workspace TEXT NOT NULL, folder TEXT NOT NULL, expires INTEGER NOT NULL, quota INTEGER NOT NULL);
 CREATE TABLE IF NOT EXISTS jobs(id TEXT PRIMARY KEY, link TEXT NOT NULL, name TEXT NOT NULL, size INTEGER NOT NULL, updated INTEGER NOT NULL, state TEXT NOT NULL);
 CREATE INDEX IF NOT EXISTS job_link ON jobs(link,state);
 CREATE TABLE IF NOT EXISTS collections(link TEXT PRIMARY KEY);
 CREATE TABLE IF NOT EXISTS senders(job TEXT PRIMARY KEY, label TEXT NOT NULL);
 CREATE TRIGGER IF NOT EXISTS remove_collection AFTER DELETE ON links BEGIN DELETE FROM collections WHERE link=OLD.id; END;
 CREATE TRIGGER IF NOT EXISTS remove_sender AFTER DELETE ON jobs BEGIN DELETE FROM senders WHERE job=OLD.id; END;
 UPDATE jobs SET state='uncertain' WHERE state='publishing';`); e != nil {
		db.Close()
		return nil, e
	}
	s.parts = make(chan struct{}, 12)
	s.workers = make(chan struct{}, 4)
	s.db = db
	return db, nil
}

type dropLink struct {
	id, workspace, folder       string
	expires, quota, used, count int64
	grouped                     bool
}

func (v dropLink) item() map[string]any {
	w, p := v.workspace, ""
	if strings.HasPrefix(w, "/") {
		p = w
		w = ""
	}
	return map[string]any{"id": v.id, "workspaceId": w, "path": p, "folderId": v.folder, "url": "/space/drop.html#" + v.id, "expiresAt": v.expires, "quotaBytes": v.quota, "usedBytes": v.used, "files": v.count, "grouped": v.grouped}
}

// Workspace IDs never start with a slash. Ordinary links bind a canonical
// destination path and the immutable mount ID in the existing links table.
func dropRegular(id, p string) (memberSpace, error) {
	c, e := memberReadConfig()
	if e != nil {
		return memberSpace{}, e
	}
	for _, f := range c.Spaces {
		if f.ID != id {
			continue
		}
		if ws, _ := workspaceField(f.ID); ws != "" {
			return memberSpace{}, bad
		}
		if p != "" && (!validPath(p, false) || p != "/"+f.Name && !strings.HasPrefix(p, "/"+f.Name+"/")) {
			return memberSpace{}, bad
		}
		return f, nil
	}
	return memberSpace{}, bad
}
func (s *dropStore) lookup(id string) (v dropLink, folder memberSpace, e error) {
	if !dropID.MatchString(id) {
		return v, folder, dropGone
	}
	now := time.Now().UnixMilli()
	e = s.db.QueryRow("SELECT id,workspace,folder,expires,quota,EXISTS(SELECT 1 FROM collections WHERE link=links.id) FROM links WHERE id=? AND expires>?", id, now).Scan(&v.id, &v.workspace, &v.folder, &v.expires, &v.quota, &v.grouped)
	if errors.Is(e, sql.ErrNoRows) {
		return v, folder, dropGone
	}
	if e != nil {
		return v, folder, e
	}
	if strings.HasPrefix(v.workspace, "/") {
		folder, e = dropRegular(v.folder, v.workspace)
	} else {
		folder, e = s.inbox(v.workspace)
	}
	if e != nil || folder.ID != v.folder {
		return v, folder, dropGone
	}
	return v, folder, nil
}
func dropOwner(w http.ResponseWriter, r *http.Request, c credentials, op string, d map[string]any) error {
	if e := authenticate(r, c); e != nil {
		return e
	}
	a, e := rights(c.u)
	if e != nil || !a.Owner {
		return denied
	}
	if limited("drop-owner:"+c.u, 120) {
		return slow
	}
	if op == "drop-create" && field(d, "folderId") != "" {
		if field(d, "workspaceId") != "" {
			return bad
		}
		p := field(d, "path")
		f, e := dropRegular(field(d, "folderId"), p)
		if e != nil {
			return bad
		}
		if p == "" {
			p = "/" + f.Name
		}
		files, e := findFiles(r, c, p, true)
		if e != nil || len(files) != 1 || !files[0].Dir {
			return bad
		}
		d["path"] = p
	}
	result, e := guestDrops.manage(op, r.Method, d)
	if e == nil {
		respond(w, 200, result)
	}
	return e
}
func (s *dropStore) manage(op, method string, d map[string]any) (any, error) {
	db, e := s.open(true)
	if e != nil {
		return nil, e
	}
	now := time.Now()
	switch {
	case op == "drops" && method == "GET":
		rows, e := db.Query(`SELECT l.id,l.workspace,l.folder,l.expires,l.quota,
 COALESCE(SUM(j.size),0),COUNT(CASE WHEN j.state='done' THEN 1 END),EXISTS(SELECT 1 FROM collections WHERE link=l.id)
 FROM links l LEFT JOIN jobs j ON j.link=l.id AND j.state!='failed'
 WHERE l.expires>? GROUP BY l.id ORDER BY l.expires DESC`, now.UnixMilli())
		if e != nil {
			return nil, e
		}
		defer rows.Close()
		items := []any{}
		for rows.Next() {
			var v dropLink
			if e = rows.Scan(&v.id, &v.workspace, &v.folder, &v.expires, &v.quota, &v.used, &v.count, &v.grouped); e != nil {
				return nil, e
			}
			items = append(items, v.item())
		}
		return map[string]any{"items": items}, rows.Err()
	case op == "drop-create" && method == "POST":
		id := field(d, "workspaceId")
		var f memberSpace
		if key := field(d, "folderId"); key != "" {
			id = field(d, "path")
			if id == "" {
				return nil, bad
			}
			f, e = dropRegular(key, id)
		} else {
			if strings.HasPrefix(id, "/") {
				return nil, bad
			}
			f, e = s.inbox(id)
		}
		if e != nil {
			return nil, bad
		}
		days, gib := memberNumber(d["days"], 30), memberNumber(d["gib"], int(f.GiB))
		if days == 0 || gib == 0 {
			return nil, problem{400, "Укажите срок от 1 до 30 дней и лимит в пределах квоты входящих."}
		}
		v := dropLink{id: token(), workspace: id, folder: f.ID, quota: int64(gib) << 30, expires: now.Add(time.Duration(days) * 24 * time.Hour).UnixMilli()}
		v.grouped, _ = d["grouped"].(bool)
		tx, e := db.Begin()
		if e != nil {
			return nil, e
		}
		defer tx.Rollback()
		res, e := tx.Exec("INSERT INTO links SELECT ?,?,?,?,? WHERE (SELECT COUNT(*) FROM links WHERE expires>?)<500", v.id, id, f.ID, v.expires, v.quota, now.UnixMilli())
		if e != nil {
			return nil, e
		}
		if n, e := res.RowsAffected(); e != nil || n != 1 {
			return nil, problem{409, "Сначала закройте старые ссылки."}
		}
		if v.grouped {
			if _, e = tx.Exec("INSERT INTO collections(link) VALUES (?)", v.id); e != nil {
				return nil, e
			}
		}
		if e = tx.Commit(); e != nil {
			return nil, e
		}
		return v.item(), nil
	case op == "drop-report" && method == "POST":
		return s.report(field(d, "id"))
	case op == "drop-revoke" && method == "POST":
		s.commit.Lock()
		defer s.commit.Unlock()
		id := field(d, "id")
		if !dropID.MatchString(id) {
			return nil, bad
		}
		_, e := db.Exec("UPDATE links SET expires=0 WHERE id=?", id)
		return map[string]bool{"ok": true}, e
	default:
		return nil, bad
	}
}
func dropPublic(w http.ResponseWriter, r *http.Request) {
	if r.Method != "POST" || r.Header.Get("X-Space") != "1" || r.Header.Get("Sec-Fetch-Site") == "cross-site" ||
		(r.Header.Get("Origin") != "" && r.Header.Get("Origin") != "https://"+domain) {
		fail(w, r, denied)
		return
	}
	op := strings.TrimPrefix(r.URL.Path, apiPrefix+"inbox/")
	ip := clientIP(r)
	if limited("drop:"+ip, 12000) || (op == "start" && limited("drop-start:"+ip, 180)) {
		fail(w, r, slow)
		return
	}
	s := guestDrops
	if _, e := s.open(false); e != nil {
		fail(w, r, e)
		return
	}
	select {
	case s.parts <- struct{}{}:
		defer func() { <-s.parts }()
	default:
		fail(w, r, slow)
		return
	}
	ctl := http.NewResponseController(w)
	deadline := 15 * time.Second
	if op == "part" {
		deadline = 3 * time.Minute
	}
	if ctl.SetReadDeadline(time.Now().Add(deadline)) == nil {
		defer ctl.SetReadDeadline(time.Time{})
	}
	data, code, e := s.handle(r, op)
	if e != nil {
		fail(w, r, e)
		return
	}
	respond(w, code, data)
}
func (s *dropStore) handle(r *http.Request, op string) (any, int, error) {
	link, folder, e := s.lookup(r.Header.Get("X-Space-Drop"))
	if e != nil {
		return nil, 0, e
	}
	if op == "inspect" {
		summary := map[string]any{"name": strings.TrimSuffix(folder.Name, " · Входящие"), "quotaBytes": link.quota, "expiresAt": link.expires}
		if link.grouped {
			summary["batch"] = token()
		}
		return summary, 200, nil
	}
	if op == "start" {
		var input struct {
			Name   string
			Size   int64
			Sender string
			Batch  string
		}
		data, e := io.ReadAll(io.LimitReader(r.Body, 4097))
		if e != nil || len(data) > 4096 || !utf8.Valid(data) || json.Unmarshal(data, &input) != nil {
			return nil, 0, bad
		}
		name := input.Name
		if len(name) == 0 || len(name) > 230 || strings.TrimSpace(name) != name || strings.HasSuffix(name, ".") || memberDevice.MatchString(name) ||
			strings.HasPrefix(strings.ToLower(name), ".space-") || strings.ContainsAny(name, "\\/:*?\"<>|") || strings.IndexFunc(name, func(r rune) bool { return unicode.IsControl(r) || unicode.In(r, unicode.Cf) }) >= 0 {
			return nil, 0, problem{400, "Переименуйте файл и повторите отправку."}
		}
		if input.Size < 0 || input.Size > link.quota || input.Size > s.capacity {
			return nil, 0, dropFull
		}
		var label string
		if link.grouped {
			label = dropSender(link.id, input.Batch, input.Sender)
			if label == "" {
				return nil, 0, problem{400, "Проверьте имя отправителя."}
			}
		}
		id := token()
		if !enoughSpace(s.dir, input.Size*2) {
			return nil, 0, dropFull
		}
		now := time.Now().UnixMilli()
		// Reserve bytes and one of a bounded number of slots in a single SQLite write.
		tx, e := s.db.Begin()
		if e != nil {
			return nil, 0, e
		}
		defer tx.Rollback()
		res, e := tx.Exec(`INSERT INTO jobs SELECT ?,?,?,?,?,'pending'
 WHERE EXISTS(SELECT 1 FROM links WHERE id=? AND expires>?)
 AND (SELECT COUNT(*) FROM jobs WHERE link=? AND state!='failed')<2000
 AND (SELECT COUNT(*) FROM jobs WHERE link=? AND state IN ('pending','publishing'))<48
 AND (SELECT COALESCE(SUM(size),0) FROM jobs WHERE link=? AND state!='failed')<=?
 AND (SELECT COUNT(*) FROM jobs WHERE state IN ('pending','publishing'))<512
 AND (SELECT COALESCE(SUM(size),0) FROM jobs WHERE state IN ('pending','publishing'))<=?`,
			id, link.id, name, input.Size, now, link.id, now, link.id, link.id, link.id, link.quota-input.Size, s.capacity-input.Size)
		if e != nil {
			return nil, 0, e
		}
		if n, e := res.RowsAffected(); e != nil || n != 1 {
			return nil, 0, dropFull
		}
		if label != "" {
			if _, e = tx.Exec("INSERT INTO senders(job,label) VALUES (?,?)", id, label); e != nil {
				return nil, 0, e
			}
		}
		if e = tx.Commit(); e != nil {
			return nil, 0, e
		}
		return map[string]any{"upload": id, "offset": 0}, 200, nil
	}
	id := r.Header.Get("X-Space-Upload")
	if !dropID.MatchString(id) {
		return nil, 0, bad
	}
	lane := s.lane(id)
	lane.Lock()
	defer lane.Unlock()
	var name, state string
	var size int64
	if e = s.db.QueryRow("SELECT name,size,state FROM jobs WHERE id=? AND link=?", id, link.id).Scan(&name, &size, &state); e != nil {
		return nil, 0, dropGone
	}
	if op == "finish" {
		switch state {
		case "done":
			return map[string]bool{"done": true}, 200, nil
		case "publishing":
			return map[string]bool{"done": false}, 202, nil
		case "failed":
			return nil, 0, problem{502, "Не удалось сохранить файл. Свяжитесь с организатором."}
		case "uncertain":
			return nil, 0, problem{409, "Попросите организатора проверить получение файла."}
		}
	}
	if state != "pending" {
		return nil, 0, dropGone
	}
	file := s.file(id)
	if op == "cancel" {
		if e = s.discard(id); e != nil {
			return nil, 0, e
		}
		return map[string]bool{"ok": true}, 200, nil
	}
	if op != "part" && op != "finish" {
		return nil, 0, bad
	}
	f, e := os.OpenFile(file, os.O_CREATE|os.O_RDWR, 0600)
	if e != nil {
		return nil, 0, dropFull
	}
	defer f.Close()
	fi, e := f.Stat()
	if e != nil || !fi.Mode().IsRegular() {
		return nil, 0, dropFailed
	}
	offset := fi.Size()
	if op == "part" {
		pos, err := strconv.ParseInt(r.Header.Get("X-Space-Offset"), 10, 64)
		count := r.ContentLength
		if err != nil || pos < 0 || pos > offset || count < 1 || count > 2<<20 || count > size-pos {
			return nil, 0, bad
		}
		if pos != offset {
			if pos+count == offset {
				return map[string]int64{"offset": offset}, 200, nil
			}
			return nil, 0, dropPending
		}
		if !enoughSpace(s.dir, count) {
			return nil, 0, dropFull
		}
		buf := dropBuffers.Get().(*[128 << 10]byte)
		defer dropBuffers.Put(buf)
		n, err := io.CopyBuffer(io.NewOffsetWriter(f, pos), io.LimitReader(r.Body, count), buf[:])
		if n != count || err != nil {
			f.Truncate(pos)
			return nil, 0, dropPending
		}
		if f.Sync() != nil {
			f.Truncate(pos)
			return nil, 0, dropFull
		}
		if _, e = s.db.Exec("UPDATE jobs SET updated=? WHERE id=?", time.Now().UnixMilli(), id); e != nil {
			return nil, 0, e
		}
		return map[string]int64{"offset": offset + count}, 200, nil
	}
	if offset != size {
		return nil, 0, dropPending
	}
	if !enoughSpace(s.dir, size) {
		return nil, 0, dropFull
	}
	select {
	case s.workers <- struct{}{}:
	default:
		return nil, 0, slow
	}
	if _, e = s.db.Exec("UPDATE jobs SET state='publishing' WHERE id=?", id); e != nil {
		<-s.workers
		return nil, 0, e
	}
	go s.publish(link, folder, id, name, size)
	return map[string]bool{"done": false}, 202, nil
}
func (s *dropStore) file(id string) string { return filepath.Join(s.dir, id+".part") }
func (s *dropStore) lane(id string) *sync.Mutex {
	return &s.lanes[(int(id[0])*31+int(id[1]))%len(s.lanes)]
}
func (s *dropStore) discard(id string) error {
	if e := os.Remove(s.file(id)); e != nil && !os.IsNotExist(e) {
		return e
	}
	_, e := s.db.Exec("DELETE FROM jobs WHERE id=?", id)
	return e
}
func dropCleanup(now time.Time) {
	s := guestDrops
	if _, e := s.open(false); e != nil {
		return
	}
	s.cleanup(now)
}
func (s *dropStore) cleanup(now time.Time) {
	obsolete := `(state!='publishing' AND (link IN (SELECT id FROM links WHERE expires<=?) OR (state IN ('pending','failed') AND updated<?)))`
	args := []any{now.UnixMilli(), now.Add(-time.Hour).UnixMilli()}
	rows, e := s.db.Query("SELECT id FROM jobs WHERE "+obsolete+" LIMIT 256", args...)
	if e != nil {
		return
	}
	var ids []string
	for rows.Next() {
		var id string
		if rows.Scan(&id) == nil && dropID.MatchString(id) {
			ids = append(ids, id)
		}
	}
	rows.Close()
	for _, id := range ids {
		lane := s.lane(id)
		if !lane.TryLock() {
			continue
		}
		var confirmed string
		if s.db.QueryRow("SELECT id FROM jobs WHERE "+obsolete+" AND id=?", append(args, id)...).Scan(&confirmed) == nil {
			s.discard(id)
		}
		lane.Unlock()
	}
	s.db.Exec("DELETE FROM links WHERE expires<=? AND NOT EXISTS (SELECT 1 FROM jobs WHERE jobs.link=links.id)", now.UnixMilli())
}
