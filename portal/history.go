package main

import (
	"context"
	"database/sql"
	"errors"
	"fmt"
	"log"
	"net/http"
	"os"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"sync"
	"time"

	_ "modernc.org/sqlite"
)

// A lock covers a complete subtree, including a not-yet-created path. Operations
// on unrelated files can proceed independently, even within the same folder.
type historyLock struct {
	paths []string
	read  bool
}

var fileLocks = struct {
	sync.Mutex
	active  map[*historyLock]bool
	changed chan struct{}
}{active: map[*historyLock]bool{}, changed: make(chan struct{})}

func pathsOverlap(a, b string) bool {
	return a == b || strings.HasPrefix(a, b+"/") || strings.HasPrefix(b, a+"/")
}
func (l *historyLock) blocked() bool {
	for other := range fileLocks.active {
		if l.read && other.read {
			continue
		}
		for _, a := range l.paths {
			for _, b := range other.paths {
				if pathsOverlap(a, b) {
					return true
				}
			}
		}
	}
	return false
}
func lockPaths(ctx context.Context, read bool, paths ...string) (func(), error) {
	l := &historyLock{paths: paths, read: read}
	ctx, cancel := context.WithTimeout(ctx, 25*time.Second)
	defer cancel()
	fileLocks.Lock()
	for l.blocked() {
		ch := fileLocks.changed
		fileLocks.Unlock()
		select {
		case <-ctx.Done():
			return nil, upstreamError(423)
		case <-ch:
		}
		fileLocks.Lock()
	}
	fileLocks.active[l] = true
	fileLocks.Unlock()
	return func() {
		fileLocks.Lock()
		delete(fileLocks.active, l)
		close(fileLocks.changed)
		fileLocks.changed = make(chan struct{})
		fileLocks.Unlock()
	}, nil
}
func historyReadLock(ctx context.Context, p string) (func(), error) { return lockPaths(ctx, true, p) }

type journal struct {
	db          *sql.DB
	dir         string
	limit, days int64
	mu          sync.Mutex
	reserved    int64
	reading     map[string]bool
	// Resolve the stable folder ID again when restoring. Never restore into
	// a different space which happens to have the same display name.
	space   func(string, string) (string, error)
	workers chan struct{}
}

var historyJournal *journal
var historyFull = problem{507, "Не хватает места для сохранения версии. Попросите владельца освободить место в корзине или истории."}
var expiredVersion = problem{404, "Эта версия уже восстановлена, удалена или срок хранения истёк."}
var archiveName = regexp.MustCompile("^[0-9a-f]{64}[.]tar$")

func spaceIdentity(user, p string) (string, error) {
	cfg, e := memberReadConfig()
	if e != nil {
		return "", e
	}
	top, _, _ := strings.Cut(strings.TrimPrefix(p, "/"), "/")
	for _, s := range cfg.Spaces {
		if s.Name == top && cfg.users[user][s.ID] == "write" {
			return s.ID, nil
		}
	}
	return "", denied
}
func openHistory(root string) (*journal, error) {
	days, e := strconv.ParseInt(env("SPACE_HISTORY_DAYS", "30"), 10, 64)
	if e != nil || days < 1 || days > 3650 {
		return nil, errors.New("invalid SPACE_HISTORY_DAYS")
	}
	limit, e := strconv.ParseInt(env("SPACE_HISTORY_BYTES", "34359738368"), 10, 64)
	if e != nil || limit < 1 || limit > 1<<55 {
		return nil, errors.New("invalid SPACE_HISTORY_BYTES")
	}
	dir := filepath.Join(root, "history")
	if e = os.MkdirAll(dir, 0700); e != nil {
		return nil, e
	}
	info, e := os.Lstat(dir)
	if e != nil || !info.IsDir() {
		return nil, errors.New("invalid history directory")
	}
	if e = os.Chmod(dir, 0700); e != nil {
		return nil, e
	}
	db, e := sql.Open("sqlite", filepath.Join(dir, "history.sqlite3"))
	if e != nil {
		return nil, e
	}
	db.SetMaxOpenConns(1)
	j := &journal{db: db, dir: dir, limit: limit, days: days, reading: map[string]bool{}, space: spaceIdentity, workers: make(chan struct{}, 4)}
	if e = j.init(); e != nil {
		db.Close()
		return nil, e
	}
	return j, nil
}
func (j *journal) init() error {
	_, e := j.db.Exec(`PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA secure_delete=ON;
 CREATE TABLE IF NOT EXISTS events (
 id INTEGER PRIMARY KEY AUTOINCREMENT, at INTEGER NOT NULL, expires INTEGER NOT NULL,
 username TEXT NOT NULL, action TEXT NOT NULL, path TEXT NOT NULL, dest TEXT NOT NULL, space TEXT NOT NULL,
 dir INTEGER NOT NULL, size INTEGER NOT NULL, archive TEXT NOT NULL, digest TEXT NOT NULL, bytes INTEGER NOT NULL, pending INTEGER NOT NULL);
 CREATE INDEX IF NOT EXISTS expiry ON events(expires);
 CREATE INDEX IF NOT EXISTS archives ON events(archive) WHERE archive!='';
 CREATE INDEX IF NOT EXISTS file_versions ON events(space,(CASE WHEN dest='' THEN path ELSE dest END),id) WHERE archive!='' AND dir=0;
 DELETE FROM events WHERE pending=1 AND archive='';
 UPDATE events SET pending=0,action='snapshot' WHERE pending=1;`)
	if e != nil {
		return e
	}
	// A complete, synced archive always has an index entry before a destructive
	// operation can start. Only unreferenced files from interrupted staging go.
	entries, e := os.ReadDir(j.dir)
	if e != nil {
		return e
	}
	for _, f := range entries {
		if !archiveName.MatchString(f.Name()) {
			continue
		}
		var id int64
		e = j.db.QueryRow("SELECT id FROM events WHERE archive=? AND archive!=''", f.Name()).Scan(&id)
		if e == sql.ErrNoRows {
			e = os.Remove(filepath.Join(j.dir, f.Name()))
		}
		if e != nil {
			return e
		}
	}
	return j.expire(time.Now())
}

type historyRow struct {
	ID                     string `json:"id"`
	Action                 string `json:"action"`
	Path                   string `json:"path"`
	To                     string `json:"to"`
	User                   string `json:"username"`
	At                     int64  `json:"at"`
	Dir                    bool   `json:"dir"`
	Size                   int64  `json:"size"`
	CanRestore             bool   `json:"canRestore"`
	Expires                int64  `json:"expiresAt"`
	space, archive, digest string
	bytes                  int64
}

func (j *journal) usage() (int64, error) {
	var n int64
	e := j.db.QueryRow("SELECT COALESCE(SUM(bytes),0) FROM events WHERE archive!=''").Scan(&n)
	return n, e
}
func (j *journal) list(before string, trash bool) (any, error) {
	var cursor int64 = 1<<63 - 1
	var e error
	if before != "" {
		cursor, e = strconv.ParseInt(before, 10, 64)
		if e != nil || cursor < 1 {
			return nil, bad
		}
	}
	filter := ""
	if trash {
		filter = " AND action='delete' AND archive!=''"
	}
	used, e := j.usage()
	if e != nil {
		return nil, e
	}
	rows, e := j.db.Query(`SELECT id,action,path,dest,username,at,dir,size,archive!='',expires FROM events
 WHERE pending=0 AND expires>? AND id<?`+filter+" ORDER BY id DESC LIMIT 101", time.Now().UnixMilli(), cursor)
	if e != nil {
		return nil, e
	}
	defer rows.Close()
	items := []historyRow{}
	next := ""
	for rows.Next() {
		var v historyRow
		if e = rows.Scan(&v.ID, &v.Action, &v.Path, &v.To, &v.User, &v.At, &v.Dir, &v.Size, &v.CanRestore, &v.Expires); e != nil {
			return nil, e
		}
		if len(items) == 100 {
			next = items[len(items)-1].ID
			break
		}
		items = append(items, v)
	}
	if e = rows.Err(); e != nil {
		return nil, e
	}
	return map[string]any{"items": items, "next": next, "days": j.days, "limitBytes": j.limit, "usedBytes": used}, nil
}

// Index the original bytes durably before forwarding DELETE or a replacement.
func (j *journal) stage(v *historyRow) error {
	now := time.Now()
	j.mu.Lock()
	defer j.mu.Unlock()
	defer func() { j.reserved -= v.bytes }()
	res, e := j.db.Exec(`INSERT INTO events(at,expires,username,action,path,dest,space,dir,size,archive,digest,bytes,pending) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,1)`,
		now.UnixMilli(), now.Add(time.Duration(j.days)*24*time.Hour).UnixMilli(), v.User, v.Action, v.Path, v.To, v.space, v.Dir, v.Size, v.archive, v.digest, v.bytes)
	if e != nil {
		return e
	}
	id, e := res.LastInsertId()
	v.ID = strconv.FormatInt(id, 10)
	return e
}

func (j *journal) unlink(name string) error {
	if name == "" {
		return nil
	}
	if !archiveName.MatchString(name) {
		return errors.New("invalid history archive")
	}
	e := os.Remove(filepath.Join(j.dir, name))
	if os.IsNotExist(e) {
		return nil
	}
	return e
}
func (j *journal) finish(v *historyRow, ok, uncertain bool) {
	var e error
	switch {
	case ok:
		live.push(v.User, v.Action, v.Path, v.To, v.Size, v.Dir)
		_, e = j.db.Exec("UPDATE events SET pending=0 WHERE id=?", v.ID)
	case uncertain && v.archive != "":
		_, e = j.db.Exec("UPDATE events SET pending=0,action='snapshot' WHERE id=?", v.ID)
	default:
		if _, e = j.db.Exec("DELETE FROM events WHERE id=?", v.ID); e == nil {
			e = j.unlink(v.archive)
		}
	}
	if e != nil {
		log.Print("Space: history commit unavailable")
	}
}
func (j *journal) expire(now time.Time) error {
	j.mu.Lock()
	defer j.mu.Unlock()
	rows, e := j.db.Query("SELECT id,archive FROM events WHERE pending=0 AND expires<=? LIMIT 512", now.UnixMilli())
	if e != nil {
		return e
	}
	defer rows.Close()
	batch := map[string]string{}
	for rows.Next() {
		var id, name string
		if e = rows.Scan(&id, &name); e != nil {
			return e
		}
		batch[id] = name
	}
	if e = rows.Err(); e != nil {
		return e
	}
	for id, name := range batch {
		if j.reading[id] {
			continue
		}
		if e = j.unlink(name); e != nil {
			return e
		}
		if _, e = j.db.Exec("DELETE FROM events WHERE id=?", id); e != nil {
			return e
		}
	}
	return nil
}
func (j *journal) acquire(id string) (historyRow, error) {
	var v historyRow
	n, e := strconv.ParseInt(id, 10, 64)
	if e != nil || n < 1 || strconv.FormatInt(n, 10) != id {
		return v, bad
	}
	j.mu.Lock()
	defer j.mu.Unlock()
	if j.reading[id] {
		return v, upstreamError(423)
	}
	e = j.db.QueryRow(`SELECT id,action,path,dest,space,dir,size,archive,digest,bytes FROM events WHERE id=? AND pending=0 AND expires>? AND archive!=''`, n, time.Now().UnixMilli()).Scan(&v.ID, &v.Action, &v.Path, &v.To, &v.space, &v.Dir, &v.Size, &v.archive, &v.digest, &v.bytes)
	if e == sql.ErrNoRows {
		return v, expiredVersion
	}
	if e != nil {
		return v, e
	}
	if !archiveName.MatchString(v.archive) || !validPath(v.Path, true) {
		return v, bad
	}
	j.reading[id] = true
	return v, nil
}
func (j *journal) release(id string) {
	j.mu.Lock()
	defer j.mu.Unlock()
	delete(j.reading, id)
}
func (j *journal) consume(v *historyRow) error {
	if e := j.unlink(v.archive); e != nil {
		return e
	}
	_, e := j.db.Exec("UPDATE events SET archive='',bytes=0,digest='' WHERE id=?", v.ID)
	return e
}

func historyAPI(w http.ResponseWriter, r *http.Request, c credentials, op string, d map[string]any) error {
	if e := authenticate(r, c); e != nil {
		return e
	}
	a, e := rights(c.u)
	if e != nil || !a.Owner {
		return denied
	}
	j := historyJournal
	if j == nil {
		return fmt.Errorf("history unavailable")
	}
	if r.Method == "GET" && (op == "history" || op == "trash") {
		value, e := j.list(r.URL.Query().Get("before"), op == "trash")
		if e != nil {
			return e
		}
		respond(w, 200, value)
		return nil
	}
	if r.Method != "POST" || (op != "restore" && op != "purge") {
		return bad
	}
	if limited("history:"+c.u, 90) {
		return slow
	}
	v, e := j.acquire(field(d, "id"))
	if e != nil {
		return e
	}
	defer j.release(v.ID)
	data := map[string]any{"ok": true}
	if op == "purge" {
		if e = j.consume(&v); e != nil {
			return e
		}
	} else {
		p, e := j.restore(r, c, v)
		if e != nil {
			return e
		}
		data["path"] = p
		if e = j.consume(&v); e != nil {
			log.Print("Space: restored snapshot cleanup pending")
		}
		changed()
	}
	respond(w, 200, data)
	return nil
}
