package main

import (
	"database/sql"
	"net/http"
	"path"
	"strconv"
	"time"
)

const (
	fileDirect = 64
	fileFeed   = 128
)

// Keep one feed entry per author and shared root for each 30 second burst.
// The first path is immutable, even when later items increase the count.
const fileNoticeSQL = `
CREATE TABLE IF NOT EXISTS upload_prefs(login TEXT PRIMARY KEY,direct_since INTEGER NOT NULL,feed_since INTEGER NOT NULL);
CREATE INDEX IF NOT EXISTS feed_batch ON notices(space,actor,id DESC) WHERE kind=128;
CREATE INDEX IF NOT EXISTS file_recipient ON notices(recipient,space,actor,path,at) WHERE kind=64;
CREATE INDEX IF NOT EXISTS file_author ON events(space,(CASE WHEN dest='' THEN path ELSE dest END),id DESC) WHERE pending=0;
DROP TRIGGER IF EXISTS notice_files;
CREATE TRIGGER IF NOT EXISTS notice_upload AFTER UPDATE OF pending ON events
 WHEN OLD.pending=1 AND NEW.pending=0 AND NEW.action='create' AND NEW.dir=0 AND NEW.path NOT GLOB '*/.space-*.part'
 BEGIN
 UPDATE notices SET detail=CAST(detail AS INTEGER)+1
 WHERE id=(SELECT id FROM notices WHERE kind=128 AND actor=NEW.username AND space=NEW.space ORDER BY id DESC LIMIT 1)
 AND at BETWEEN NEW.at-30000 AND NEW.at;
 INSERT INTO notices(at,kind,recipient,space,actor,title,detail,path)
 SELECT NEW.at,128,'',NEW.space,NEW.username,NEW.username||' загрузил файл','1',NEW.path WHERE changes()=0;
 END;
`

func fileNoticeText(n *noticeRow) {
	if n.Kind != fileFeed && n.Kind != fileDirect {
		return
	}
	count, _ := strconv.Atoi(n.Detail)
	n.Detail = path.Base(n.Path)
	if n.Kind == fileFeed && count > 1 {
		n.Detail += " · +" + strconv.Itoa(count-1)
	}
}

func loadNoticePrefs(db *sql.DB, user string) (seen int64, mask int, direct, feed int64, err error) {
	var since sql.NullInt64
	err = db.QueryRow(`SELECT p.seen,p.muted,COALESCE(f.direct_since,0),f.feed_since FROM notice_prefs p
 LEFT JOIN upload_prefs f ON p.login=f.login WHERE p.login=?`, user).Scan(&seen, &mask, &direct, &since)
	if err == sql.ErrNoRows {
		err = nil
	}
	if !since.Valid {
		mask |= fileFeed
		if mask&63 == 63 {
			mask |= fileDirect
		}
	}
	feed = since.Int64
	return
}

var prefMu = make(chan struct{}, 1)

func saveNoticePrefs(user string, mask int, modern bool) error {
	if mask < 0 || mask > 255 {
		return bad
	}
	prefMu <- struct{}{}
	defer func() { <-prefMu }()
	_, old, direct, feed, e := loadNoticePrefs(noticeDB, user)
	if e != nil {
		return e
	}
	if !modern && mask <= 63 {
		if mask == 63 {
			mask = 255
		} else {
			mask |= old & (fileDirect | fileFeed)
		}
	}
	tx, e := noticeDB.Begin()
	if e != nil {
		return e
	}
	defer tx.Rollback()
	var last int64
	if e = tx.QueryRow("SELECT COALESCE(MAX(id),0) FROM notices").Scan(&last); e != nil {
		return e
	}
	if old&fileDirect != 0 && mask&fileDirect == 0 {
		direct = last
	}
	if old&fileFeed != 0 && mask&fileFeed == 0 {
		feed = last
	}
	if _, e = tx.Exec("INSERT INTO notice_prefs(login,muted) VALUES(?,?) ON CONFLICT(login) DO UPDATE SET muted=excluded.muted", user, mask); e != nil {
		return e
	}
	if _, e = tx.Exec("INSERT OR REPLACE INTO upload_prefs VALUES(?,?,?)", user, direct, feed); e != nil {
		return e
	}
	return tx.Commit()
}

func notifyFileAPI(w http.ResponseWriter, r *http.Request, c credentials, d map[string]any) error {
	if noticeDB == nil {
		return upstreamError(502)
	}
	p, user := field(d, "path"), field(d, "recipient")
	if !validPath(p, true) || liveHidden(p) || !memberName.MatchString(user) || len(d) != 2 {
		return bad
	}
	if limited("notify-file:"+c.u, 60) {
		return slow
	}
	b := readyBatch{Path: p, Members: []string{user}}
	scope, _, err := b.access(c.u)
	if err != nil {
		return err
	}
	unlock, err := historyReadLock(r.Context(), p)
	if err != nil {
		return err
	}
	defer unlock()
	items, err := davItems(r, c, p, true, true)
	if err != nil {
		return err
	}
	if items[0].Dir {
		return bad
	}
	memberMutex.Lock()
	defer memberMutex.Unlock()
	grantSync.Lock()
	defer grantSync.Unlock()
	current, _, err := b.access(c.u)
	if err != nil || scope != current {
		return denied
	}
	// Never attribute another user's file to the caller. A newer parent
	// directory move or restore also invalidates the historical attribution.
	var author string
	var size int64
	err = noticeDB.QueryRowContext(r.Context(), `WITH last AS (
 SELECT id,username,action,size FROM events WHERE pending=0 AND space=? AND (CASE WHEN dest='' THEN path ELSE dest END)=? ORDER BY id DESC LIMIT 1)
 SELECT username,size FROM last WHERE action IN ('create','replace')
 AND NOT EXISTS(SELECT 1 FROM events e WHERE e.id>last.id AND e.pending=0 AND e.dir=1
 AND (instr(?,e.path||'/')=1 OR (e.dest<>'' AND instr(?,e.dest||'/')=1)))`, scope, p, p, p).Scan(&author, &size)
	if err == sql.ErrNoRows {
		return denied
	}
	if err != nil {
		return err
	}
	if author != c.u || size != items[0].Size {
		return denied
	}
	now := time.Now().UnixMilli()
	result, err := noticeDB.ExecContext(r.Context(), `INSERT INTO notices(at,kind,recipient,space,actor,title,detail,path)
 SELECT ?,64,login,space,?,?,'',? FROM notice_grants g WHERE login=? AND space=?
 AND NOT EXISTS(SELECT 1 FROM notices n WHERE n.kind=64 AND n.recipient=g.login AND n.space=g.space AND n.actor=? AND n.path=? AND n.at>? AND n.id>g.since)`,
		now, c.u, c.u+" загрузил файл для вас", p, user, scope, c.u, p, now-60000)
	if err != nil {
		return err
	}
	n, err := result.RowsAffected()
	if err != nil {
		return err
	}
	if n > 0 {
		changed()
	}
	respond(w, 200, map[string]bool{"ok": true, "sent": n > 0})
	return nil
}
