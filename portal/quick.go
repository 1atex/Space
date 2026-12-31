package main

import (
	"context"
	"database/sql"
	"errors"
	"net/http"
	"os"
	"path"
	"regexp"
	"strings"
	"sync"
	"time"

	"space/transfer"
)

// An internal link never confers access. Recipients sign in with their own
// accounts and DAV always reads files with the recipient's credentials.
type quickStore struct {
	path    string
	mu      sync.Mutex
	db      *sql.DB
	cleaned time.Time
	source  transfer.Observer
}

var quick *quickStore
var quickID = regexp.MustCompile("^[0-9a-f]{64}$")
var quickSession = regexp.MustCompile("^[0-9a-f]{48}$")
var quickGone = problem{410, "Срок ссылки истёк, доступ закрыт или файл изменился."}

func quickConnect(gateway http.Handler) {
	source := gateway.(transfer.Observer)
	q := &quickStore{path: "secrets/quick.sqlite3", source: source}
	quick = q
	source.SetCancelHook(q.cancel)
	source.SetRecoveryHook(func(ctx context.Context, user, p, id string) (func(bool), error) {
		unlock, e := historyReadLock(ctx, p)
		if e != nil {
			return nil, e
		}
		return func(match bool) {
			defer unlock()
			if match {
				_ = q.finish(user, p, id, true)
			}
		}, nil
	})
}

func (q *quickStore) open(create bool) (*sql.DB, error) {
	q.mu.Lock()
	defer q.mu.Unlock()
	if q.db == nil {
		if !create {
			if _, e := os.Stat(q.path); os.IsNotExist(e) {
				return nil, nil
			}
		}
		f, e := os.OpenFile(q.path, os.O_CREATE|os.O_RDWR, 0600)
		if e != nil {
			return nil, e
		}
		if e = f.Close(); e != nil {
			return nil, e
		}
		db, e := sql.Open("sqlite", q.path)
		if e != nil {
			return nil, e
		}
		db.SetMaxOpenConns(1)
		if _, e = db.Exec(`PRAGMA busy_timeout=2000; PRAGMA secure_delete=ON;
    CREATE TABLE IF NOT EXISTS links(
      id TEXT PRIMARY KEY, creator TEXT NOT NULL, path TEXT NOT NULL,
      expires INTEGER NOT NULL, session TEXT NOT NULL, etag TEXT NOT NULL, size INTEGER NOT NULL);
    CREATE INDEX IF NOT EXISTS link_user ON links(creator,session);
    CREATE INDEX IF NOT EXISTS link_expiry ON links(expires);
    CREATE INDEX IF NOT EXISTS link_path ON links(path);`); e != nil {
			db.Close()
			return nil, e
		}
		q.db = db
	}
	now := time.Now()
	if now.Sub(q.cleaned) >= time.Hour {
		if _, e := q.db.Exec("DELETE FROM links WHERE expires<=?", now.UnixMilli()); e != nil {
			return nil, e
		}
		q.cleaned = now
	}
	return q.db, nil
}

type quickLink struct {
	id, user, p  string
	expires      int64
	session, tag string
	size         int64
}

func (l quickLink) item() map[string]any {
	return map[string]any{"id": l.id, "creator": l.user, "path": l.p, "name": path.Base(l.p),
		"expiresAt": l.expires, "url": "/space/quick.html#" + l.id, "pending": l.session != "", "public": false, "protected": false}
}

const quickSelect = "SELECT id,creator,path,expires,session,etag,size FROM links WHERE expires>?"

func (l *quickLink) scan(row interface{ Scan(...any) error }) error {
	return row.Scan(&l.id, &l.user, &l.p, &l.expires, &l.session, &l.tag, &l.size)
}
func (q *quickStore) get(id string) (l quickLink, e error) {
	if !quickID.MatchString(id) {
		return l, quickGone
	}
	db, e := q.open(true)
	if e != nil {
		return l, e
	}
	e = l.scan(db.QueryRow(quickSelect+" AND id=?", time.Now().UnixMilli(), id))
	if errors.Is(e, sql.ErrNoRows) {
		e = quickGone
	}
	return l, e
}
func (q *quickStore) save(l quickLink) error {
	db, e := q.open(true)
	if e != nil {
		return e
	}
	result, e := db.Exec(`INSERT INTO links(id,creator,path,expires,session,etag,size)
 SELECT ?,?,?,?,?,?,? WHERE (SELECT COUNT(*) FROM links WHERE creator=?)<1024 AND (SELECT COUNT(*) FROM links)<16384`,
		l.id, l.user, l.p, l.expires, l.session, l.tag, l.size, l.user)
	if e != nil {
		return e
	}
	if n, e := result.RowsAffected(); e != nil || n != 1 {
		return problem{429, "Закройте неиспользуемые ссылки."}
	}
	return nil
}
func (q *quickStore) list(user string, a accountInfo) (any, error) {
	db, e := q.open(true)
	if e != nil {
		return nil, e
	}
	rows, e := db.Query(quickSelect+" AND (creator=? OR ?) ORDER BY rowid DESC", time.Now().UnixMilli(), user, a.Owner)
	if e != nil {
		return nil, e
	}
	defer rows.Close()
	items := []any{}
	visible := make(map[string]bool, len(a.Folders))
	for _, folder := range a.Folders {
		visible[folder.Name] = true
	}
	for rows.Next() {
		var l quickLink
		if e := l.scan(rows); e != nil {
			return nil, e
		}
		top, _, _ := strings.Cut(strings.TrimPrefix(l.p, "/"), "/")
		if visible[top] {
			items = append(items, l.item())
		}
	}
	return map[string]any{"items": items}, rows.Err()
}
func (q *quickStore) revoke(user, id string, owner bool) error {
	if !quickID.MatchString(id) {
		return bad
	}
	db, e := q.open(true)
	if e != nil {
		return e
	}
	res, e := db.Exec("DELETE FROM links WHERE id=? AND (creator=? OR ?)", id, user, owner)
	if e != nil {
		return e
	}
	if n, e := res.RowsAffected(); e != nil || n != 1 {
		return quickGone
	}
	return nil
}
func (q *quickStore) cancel(user, session string) error {
	if !quickSession.MatchString(session) {
		return bad
	}
	db, e := q.open(false)
	if db == nil || e != nil {
		return e
	}
	_, e = db.Exec("DELETE FROM links WHERE creator=? AND session=?", user, session)
	return e
}
func strongTag(s string) bool {
	return len(s) >= 3 && len(s) <= 512 && s[0] == '"' && s[len(s)-1] == '"' && !strings.ContainsAny(s[1:len(s)-1], "\r\n\"")
}

// Called under the same namespace lock as the successful DAV operation.
// Destroy old identities first. Bind only the exact uploading account, path
// and random v2 session. Never turn a later unrelated PUT into a valid link.
func quickChanged(user, p, auth, id string) error {
	if quick == nil {
		return nil
	}
	return quick.finish(user, p, id, false)
}
func (q *quickStore) finish(user, p, id string, recovery bool) error {
	db, e := q.open(false)
	if e != nil || db == nil {
		return e
	}
	var progress transfer.Progress
	if id != "" {
		progress = q.source.Progress(user, p, id)
	}
	if !recovery {
		// In SQLite's binary order, slash immediately precedes '0'. The
		// half-open interval covers every descendant using the path index.
		if _, e = db.Exec("DELETE FROM links WHERE session='' AND (path=? OR (path>=? AND path<?))", p, p+"/", p+"0"); e != nil {
			return e
		}
	}
	if id == "" {
		return nil
	}
	if !progress.Found || !strongTag(progress.ETag) {
		return q.cancel(user, id)
	}
	_, e = db.Exec("UPDATE links SET session='',etag=?,size=? WHERE creator=? AND path=? AND session=?", progress.ETag, progress.Offset, user, p, id)
	return e
}
