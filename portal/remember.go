package main

import (
	"crypto/sha256"
	"database/sql"
	"errors"
	"net/http"
	"regexp"
	"strconv"
	"strings"
	"time"
)

const rememberedLifetime = 30 * 24 * time.Hour

const browserSchema = `
CREATE TABLE IF NOT EXISTS browser_sessions (
 digest BLOB PRIMARY KEY, login TEXT NOT NULL, expires INTEGER NOT NULL, sealed BLOB NOT NULL
);
CREATE INDEX IF NOT EXISTS browser_login ON browser_sessions(login);
CREATE TABLE IF NOT EXISTS name_case (login TEXT PRIMARY KEY, label TEXT NOT NULL);
DELETE FROM browser_sessions WHERE expires <= unixepoch();
`

var interactiveName = regexp.MustCompile("^[A-Za-z0-9][A-Za-z0-9_-]{0,62}$")

func canonicalLogin(label string) string {
	if !interactiveName.MatchString(label) {
		return ""
	}
	return strings.ToLower(label)
}

func displayName(user string) string {
	if mfa != nil {
		var label string
		if e := mfa.db.QueryRow("SELECT label FROM name_case WHERE login=?", user).Scan(&label); e == nil && canonicalLogin(label) == user {
			return label
		}
	}
	return user
}

func initialSpelling(user, label string) error {
	if mfa == nil || label == user || user == "" || canonicalLogin(label) != user {
		return nil
	}
	_, e := mfa.db.Exec("INSERT OR IGNORE INTO name_case(login,label) VALUES(?,?)", user, label)
	return e
}

func setDisplayName(user, label string) error {
	if user == "" || canonicalLogin(label) != user || mfa == nil {
		return bad
	}
	_, e := mfa.db.Exec("INSERT INTO name_case(login,label) VALUES(?,?) ON CONFLICT(login) DO UPDATE SET label=excluded.label", user, label)
	return e
}

func sessionContext(user string, expires int64) []byte {
	return []byte("veldisk-browser-v1\x00" + domain + "\x00" + user + "\x00" + strconv.FormatInt(expires, 10))
}

// The cookie is the only holder of the random key. A database backup contains
// neither usable session tokens nor unencrypted WebDAV credentials.
func saveBrowser(tx *sql.Tx, id string, c credentials) error {
	g, e := deviceAEAD(id)
	if e != nil {
		return e
	}
	digest := sha256.Sum256([]byte(id))
	expiry := c.until.Unix()
	sealed := g.Seal(nil, nil, []byte(c.p), sessionContext(c.u, expiry))
	if _, e = tx.Exec("DELETE FROM browser_sessions WHERE expires<=?", time.Now().Unix()); e != nil {
		return e
	}
	if _, e = tx.Exec("INSERT INTO browser_sessions VALUES (?,?,?,?)", digest[:], c.u, expiry, sealed); e != nil {
		return e
	}
	return nil
}

func storeSession(id string, c credentials) {
	if len(sessions) >= 2000 {
		for k := range sessions {
			delete(sessions, k)
			break
		}
	}
	sessions[id] = c
}

func session(w http.ResponseWriter, r *http.Request, c credentials, remember bool) error {
	authMu.Lock()
	defer authMu.Unlock()
	old := sid(r)
	ck := &http.Cookie{Name: cookieName, Path: "/", Secure: true, HttpOnly: true, SameSite: http.SameSiteLaxMode, MaxAge: -1}
	remember = remember && mfa != nil && c.u != ""
	if c.u != "" {
		life := 12 * time.Hour
		if remember {
			life = rememberedLifetime
		}
		ck.Value = token()
		ck.MaxAge = int(life / time.Second)
		c.until = time.Now().Add(life)
	}
	if mfa != nil && (remember || len(old) == 64) {
		tx, e := mfa.db.Begin()
		if e != nil {
			return e
		}
		defer tx.Rollback()
		if len(old) == 64 {
			digest := sha256.Sum256([]byte(old))
			if _, e = tx.Exec("DELETE FROM browser_sessions WHERE digest=?", digest[:]); e != nil {
				return e
			}
		}
		if remember {
			if e = saveBrowser(tx, ck.Value, c); e != nil {
				return e
			}
		}
		if e = tx.Commit(); e != nil {
			return e
		}
	}
	delete(sessions, old)
	if c.u != "" {
		storeSession(ck.Value, c)
	}
	http.SetCookie(w, ck)
	return nil
}

func resumeBrowser(r *http.Request) error {
	id := sid(r)
	if mfa == nil || len(id) != 64 || r.Header.Get("Authorization") != "" {
		return nil
	}
	authMu.Lock()
	defer authMu.Unlock()
	if _, ok := sessions[id]; ok {
		return nil
	}
	digest := sha256.Sum256([]byte(id))
	var user string
	var expiry int64
	var sealed []byte
	e := mfa.db.QueryRow("SELECT login,expires,sealed FROM browser_sessions WHERE digest=?", digest[:]).Scan(&user, &expiry, &sealed)
	if errors.Is(e, sql.ErrNoRows) {
		return nil
	}
	if e != nil {
		return e
	}
	if time.Now().Unix() >= expiry || !loginRE.MatchString(user) {
		return nil
	}
	g, e := deviceAEAD(id)
	if e != nil {
		return unauth
	}
	pw, e := g.Open(nil, nil, sealed, sessionContext(user, expiry))
	if e != nil {
		return unauth
	}
	storeSession(id, credentials{u: user, p: string(pw), until: time.Unix(expiry, 0)})
	return nil
}

func forgetBrowsers(user string) error {
	authMu.Lock()
	defer authMu.Unlock()
	if mfa != nil {
		if _, e := mfa.db.Exec("DELETE FROM browser_sessions WHERE login=?", user); e != nil {
			return e
		}
	}
	for k, v := range sessions {
		if v.u == user {
			delete(sessions, k)
		}
	}
	return nil
}
