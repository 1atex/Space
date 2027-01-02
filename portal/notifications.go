package main

import (
	"database/sql"
	"encoding/json"
	"log"
	"net/http"
	"strconv"
	"strings"
	"sync"
	"time"
)

// Per-mount events are shared. Each grant starts at a high-water mark,
// so a new or re-added member cannot replay earlier notices.
var noticeDB *sql.DB
var grantSync sync.Mutex

type noticeGrant struct{ user, space string }
type noticeRow struct {
	Actor  string `json:"actor,omitempty"`
	ID     int64  `json:"id"`
	At     int64  `json:"at"`
	Kind   int    `json:"kind"`
	Title  string `json:"title"`
	Detail string `json:"detail"`
	Path   string `json:"path"`
}
type noticePage struct {
	File      *noticeRow  `json:"file,omitempty"`
	FilePrefs bool        `json:"filePrefs"`
	Items     []noticeRow `json:"items"`
	Ready     *noticeRow  `json:"ready,omitempty"`
	Seen      int64       `json:"seen"`
	Muted     int         `json:"muted"`
	Unread    int         `json:"unread"`
	More      bool        `json:"more"`
	Cursor    string      `json:"cursor,omitempty"`
}

func initNotices(db *sql.DB) error {
	_, e := db.Exec(`
CREATE TABLE IF NOT EXISTS notices(
 id INTEGER PRIMARY KEY AUTOINCREMENT, at INTEGER NOT NULL, kind INTEGER NOT NULL,
 recipient TEXT NOT NULL, space TEXT NOT NULL, actor TEXT NOT NULL,
 title TEXT NOT NULL, detail TEXT NOT NULL, path TEXT NOT NULL);
CREATE INDEX IF NOT EXISTS notices_person ON notices(recipient,id);
CREATE INDEX IF NOT EXISTS notices_scope ON notices(space,id);
CREATE INDEX IF NOT EXISTS notices_time ON notices(at);
CREATE TABLE IF NOT EXISTS ready_receipts(
 sender TEXT NOT NULL, batch TEXT NOT NULL, digest TEXT NOT NULL, at INTEGER NOT NULL,
 PRIMARY KEY(sender,batch));
CREATE INDEX IF NOT EXISTS ready_expiry ON ready_receipts(at);
CREATE TABLE IF NOT EXISTS notice_grants(login TEXT,space TEXT,since INTEGER NOT NULL,role TEXT NOT NULL,PRIMARY KEY(login,space));
CREATE TABLE IF NOT EXISTS notice_prefs(login TEXT PRIMARY KEY,seen INTEGER DEFAULT 0,muted INTEGER DEFAULT 0);
` + fileNoticeSQL + `
CREATE TRIGGER IF NOT EXISTS notice_files AFTER UPDATE OF pending ON events
 WHEN OLD.pending=1 AND NEW.pending=0 AND NEW.action IN ('replace','mkdir','move','copy','delete','restore')
 BEGIN
 INSERT INTO notices(at,kind,recipient,space,actor,title,detail,path)
 VALUES(NEW.at,1,'',NEW.space,NEW.username,
 NEW.username||' '||CASE NEW.action WHEN 'mkdir' THEN 'создал папку'
 WHEN 'replace' THEN 'обновил файл' WHEN 'delete' THEN 'удалил' WHEN 'move' THEN 'переместил'
 WHEN 'copy' THEN 'скопировал' ELSE 'восстановил' END,'',
 CASE WHEN NEW.dest='' THEN NEW.path ELSE NEW.dest END);
 END;`)
	if e == nil {
		noticeDB = db
	}
	return e
}
func syncNoticeGrants() {
	if noticeDB == nil {
		return
	}
	grantSync.Lock()
	defer grantSync.Unlock()
	cfg, e := memberReadConfig()
	if e != nil {
		return
	}
	if e = refreshNoticeGrants(noticeDB, cfg); e != nil {
		log.Print("Space: notifications grant sync unavailable")
	}
}
func refreshNoticeGrants(db *sql.DB, cfg *memberConfig) error {
	tx, e := db.Begin()
	if e != nil {
		return e
	}
	defer tx.Rollback()
	old := map[noticeGrant]string{}
	rows, e := tx.Query("SELECT login,space,role FROM notice_grants")
	if e != nil {
		return e
	}
	defer rows.Close()
	for rows.Next() {
		var key noticeGrant
		var role string
		if e = rows.Scan(&key.user, &key.space, &role); e != nil {
			return e
		}
		old[key] = role
	}
	if e = rows.Err(); e != nil {
		return e
	}
	first := len(old) == 0
	var demoted []noticeGrant
	var since int64
	if e = tx.QueryRow("SELECT COALESCE(MAX(id),0) FROM notices").Scan(&since); e != nil {
		return e
	}
	names := map[string]string{}
	for _, f := range cfg.Spaces {
		names[f.ID] = f.Name
	}
	for u, spaces := range cfg.users {
		for id, role := range spaces {
			k := noticeGrant{u, id}
			was := old[k]
			delete(old, k)
			if was == role {
				continue
			}
			if was == "write" {
				demoted = append(demoted, k)
			}
			if _, e = tx.Exec("INSERT INTO notice_grants VALUES(?,?,?,?) ON CONFLICT(login,space) DO UPDATE SET role=excluded.role", u, id, since, role); e != nil {
				return e
			}
			if first || u == cfg.Owner {
				continue
			}
			desc := "Чтение"
			if role == "write" {
				desc = "Редактирование"
			}
			for _, who := range []string{u, cfg.Owner} {
				title := "Вам открыт доступ"
				if who == cfg.Owner {
					title = "Доступ получил " + u
				}
				if was != "" {
					title = "Изменены права · " + u
				}
				if _, e = tx.Exec("INSERT INTO notices(at,kind,recipient,space,actor,title,detail,path) VALUES(?,2,?,?,'',?,?, '')", time.Now().UnixMilli(), who, id, title, names[id]+" · "+desc); e != nil {
					return e
				}
			}
		}
	}
	for k := range old {
		if _, e = tx.Exec("DELETE FROM notice_grants WHERE login=? AND space=?", k.user, k.space); e != nil {
			return e
		}
		if name, ok := names[k.space]; ok && k.user != cfg.Owner && cfg.users[cfg.Owner][k.space] != "" {
			if _, e = tx.Exec("INSERT INTO notices(at,kind,recipient,space,actor,title,detail,path) VALUES(?,2,?,?,'',?,?, '')", time.Now().UnixMilli(), cfg.Owner, k.space, "Доступ закрыт · "+k.user, name); e != nil {
				return e
			}
		}
	}
	if e = deliveries.withdraw(old, demoted); e != nil {
		return e
	}
	return tx.Commit()
}
func noticeCleanup(now time.Time) {
	if noticeDB == nil {
		return
	}
	_, _ = noticeDB.Exec("DELETE FROM notices WHERE at<? OR id<=(SELECT COALESCE(MAX(id),0)-100000 FROM notices)", now.Add(-30*24*time.Hour).UnixMilli())
	_, _ = noticeDB.Exec("DELETE FROM ready_receipts WHERE at<?", now.Add(-30*24*time.Hour).UnixMilli())
}
func inboxNote(user, title, body string) { personalNotice(user, 8, title, body, "", 0) }
func personalNotice(user string, kind int, title, body, space string, quiet time.Duration) {
	if noticeDB == nil || !loginRE.MatchString(user) || len(body) > 8192 || len(title) > 1024 {
		return
	}
	now := time.Now()
	_, e := noticeDB.Exec(`INSERT INTO notices(at,kind,recipient,space,actor,title,detail,path)
 SELECT ?,?,?,?,'',?,?,''
 WHERE NOT EXISTS(SELECT 1 FROM notices WHERE recipient=? AND kind=? AND space=? AND title=? AND detail=? AND at>?)`,
		now.UnixMilli(), kind, user, space, title, body, user, kind, space, title, body, now.Add(-quiet).UnixMilli())
	if e != nil {
		log.Print("Space: could not save notification")
	}
}
func loadNotices(db *sql.DB, cfg *memberConfig, user string, before int64) (noticePage, error) {
	return readNoticePage(db, cfg, user, before, false, -1)
}

func readNoticePage(db *sql.DB, cfg *memberConfig, user string, before int64, compact bool, readyAfter int64) (noticePage, error) {
	return readNoticeSummary(db, cfg, user, before, compact, readyAfter, -1)
}
func readNoticeSummary(db *sql.DB, cfg *memberConfig, user string, before int64, compact bool, readyAfter, fileAfter int64) (noticePage, error) {
	page := noticePage{Items: []noticeRow{}, FilePrefs: true}
	grants := cfg.users[user]
	if len(grants) == 0 {
		return page, denied
	}
	seen, mask, direct, feed, e := loadNoticePrefs(db, user)
	page.Seen, page.Muted = seen, mask
	if e != nil {
		return page, e
	}
	// Match current and durable grants. Only return the destination of cross-root moves.
	filter := ` FROM notices n LEFT JOIN notice_grants g ON g.login=? AND g.space=n.space
 WHERE (n.recipient=? OR (n.recipient='' AND n.actor<>?)) AND (n.kind & ?)=0 AND n.at>=?
 AND (n.kind<>64 OR n.id>?)
 AND (n.kind<>128 OR (n.id>? AND NOT EXISTS(SELECT 1 FROM notices target
 WHERE target.kind=64 AND target.recipient=? AND target.actor=n.actor AND target.space=n.space AND target.path=n.path
 AND target.at BETWEEN n.at AND n.at+60000 AND target.id>g.since AND target.id>? AND (?&64)=0)))
 AND (n.space='' OR (n.id>g.since AND n.space IN (?` + strings.Repeat(",?", len(grants)-1) + `)))`
	args := []any{user, user, user, page.Muted, time.Now().Add(-30 * 24 * time.Hour).UnixMilli(), direct, feed, user, direct, mask}
	for id := range grants {
		args = append(args, id)
	}
	e = db.QueryRow("SELECT count(*) FROM (SELECT n.id"+filter+" AND n.id>? LIMIT 100)", append(args, page.Seen)...).Scan(&page.Unread)
	if e != nil {
		return page, e
	}
	limit := 50
	if compact {
		limit = 1
	}
	selectRows := "SELECT n.id,n.at,n.kind,n.title,n.detail,n.path,CASE WHEN n.kind IN (64,128) THEN n.actor ELSE '' END" + filter
	rows, e := db.Query(selectRows+" AND n.id<? ORDER BY n.id DESC LIMIT ?", append(args, before, limit+1)...)
	if e != nil {
		return page, e
	}
	for rows.Next() {
		var x noticeRow
		if e = rows.Scan(&x.ID, &x.At, &x.Kind, &x.Title, &x.Detail, &x.Path, &x.Actor); e != nil {
			rows.Close()
			return page, e
		}
		if len(page.Items) == limit {
			page.More = true
			break
		}
		fileNoticeText(&x)
		page.Items = append(page.Items, x)
	}
	if e = rows.Close(); e != nil {
		return page, e
	}
	if e = rows.Err(); e != nil || !compact || len(page.Items) == 0 {
		return page, e
	}
	if after := max(page.Seen, fileAfter); fileAfter >= 0 && page.Items[0].ID > after && mask&(fileDirect|fileFeed) != (fileDirect|fileFeed) {
		var x noticeRow
		e = db.QueryRow(selectRows+" AND n.kind IN (64,128) AND n.id>? AND n.id<=? ORDER BY n.id DESC LIMIT 1", append(args, after, page.Items[0].ID)...).Scan(&x.ID, &x.At, &x.Kind, &x.Title, &x.Detail, &x.Path, &x.Actor)
		if e == nil {
			fileNoticeText(&x)
			page.File = &x
		} else if e != sql.ErrNoRows {
			return page, e
		}
	}
	if readyAfter < 0 || page.Muted&readyNotice != 0 {
		return page, nil
	}
	// A later file event can hide a ready notice from the one-item tray summary.
	top := page.Items[0]
	after := max(page.Seen, readyAfter)
	if top.ID > after {
		if top.Kind == readyNotice {
			page.Ready = &top
		} else if page.More {
			var x noticeRow
			e = db.QueryRow(selectRows+" AND n.recipient=? AND n.kind=? AND n.id>? AND n.id<? ORDER BY n.id DESC LIMIT 1",
				append(args, user, readyNotice, after, top.ID)...).Scan(&x.ID, &x.At, &x.Kind, &x.Title, &x.Detail, &x.Path, &x.Actor)
			if e == nil {
				page.Ready = &x
			} else if e != sql.ErrNoRows {
				return page, e
			}
		}
	}
	return page, nil
}
func noticeAPI(w http.ResponseWriter, r *http.Request, c credentials, d map[string]any) error {
	if noticeDB == nil {
		return problem{503, "Центр уведомлений недоступен."}
	}
	if limited("notices:"+c.u, 120) {
		return slow
	}
	cfg, e := memberReadConfig()
	if e != nil {
		return e
	}
	if len(cfg.users[c.u]) == 0 {
		return denied
	}
	before := int64(1<<63 - 1)
	if r.Method == "POST" {
		switch field(d, "action") {
		case "read":
			v, e := strconv.ParseInt(field(d, "through"), 10, 64)
			if e != nil || v < 0 {
				return bad
			}
			if _, e = noticeDB.Exec("INSERT INTO notice_prefs(login,seen) SELECT ?,MIN(?,COALESCE(MAX(id),0)) FROM notices WHERE true ON CONFLICT(login) DO UPDATE SET seen=MAX(seen,excluded.seen)", c.u, v); e != nil {
				return e
			}
		case "mute":
			mask, e := strconv.Atoi(field(d, "mask"))
			if e != nil {
				return bad
			}
			modern, _ := d["filePrefs"].(bool)
			if e = saveNoticePrefs(c.u, mask, modern); e != nil {
				return e
			}
		case "failed":
			personalNotice(c.u, 4, "Не удалось передать файл", "Откройте «Передачи» на этом ПК.", "", 5*time.Minute)
		default:
			return bad
		}
	} else if x := r.URL.Query().Get("before"); x != "" {
		before, e = strconv.ParseInt(x, 10, 64)
		if e != nil || before <= 0 {
			return bad
		}
	} else if a, e := rights(c.u); e == nil {
		for _, f := range a.Folders {
			if f.QuotaBytes <= 0 || f.UsedBytes < f.QuotaBytes-f.QuotaBytes/10 {
				continue
			}
			for _, s := range cfg.Spaces {
				if s.Name == f.Name && cfg.users[c.u][s.ID] == "write" {
					personalNotice(c.u, 16, "Заканчивается место", f.Name+" · занято 90% или больше", s.ID, 24*time.Hour)
				}
			}
		}
	}
	compact := r.Method == "GET" && r.Header.Get("X-Space-Compact") == "1" && r.URL.Query().Get("before") == ""
	readyAfter := int64(-1)
	if h := r.Header.Values("X-Space-Ready-After"); compact && len(h) != 0 {
		readyAfter, e = strconv.ParseInt(h[0], 10, 64)
		if len(h) != 1 || e != nil || readyAfter < 0 {
			return bad
		}
	}
	fileAfter := int64(-1)
	if h := r.Header.Values("X-Space-File-After"); compact && len(h) != 0 {
		fileAfter, e = strconv.ParseInt(h[0], 10, 64)
		if len(h) != 1 || e != nil || fileAfter < 0 {
			return bad
		}
	}
	out, e := readNoticeSummary(noticeDB, cfg, c.u, before, compact, readyAfter, fileAfter)
	if e != nil {
		return e
	}
	w.Header().Set("Cache-Control", "private, no-store")
	if english(r) {
		for i := range out.Items {
			translateNotice(&out.Items[i])
		}
		if out.File != nil {
			translateNotice(out.File)
		}
		if out.Ready != nil {
			translateNotice(out.Ready)
		}
	}
	if since := r.Header.Get("X-Space-Notice-Cursor"); compact && since != "" {
		// Compare the authorized summary, including mute/read changes on other devices.
		body, err := json.Marshal(out)
		if err != nil {
			return err
		}
		out.Cursor = liveDigest(body)
		if since == out.Cursor {
			w.WriteHeader(http.StatusNoContent)
			return nil
		}
	}
	respond(w, 200, out)
	return nil
}
