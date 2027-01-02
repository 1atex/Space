package main

import (
	"crypto/sha256"
	"database/sql"
	"encoding/hex"
	"net/http"
	"os"
	"regexp"
	"strconv"
	"sync"
	"time"
)

// The container's working directory is /policy, just like invites.sqlite3.
// Device IDs are random installation tokens, never PC names, addresses or IPs.
var installations = &clientRegistry{path: "secrets/clients.sqlite3"}
var devicePattern = regexp.MustCompile("^[a-f0-9]{32}$")

const retention = 30 * 24 * time.Hour
const heartbeat = 5 * time.Minute
const maxInstallations = 8192
const maxPerMember = 32

type clientVersion struct {
	Channel     string `json:"channel,omitempty"`
	Available   string `json:"available,omitempty"`
	NextCheck   int64  `json:"nextCheck,omitempty"`
	Code        string `json:"code,omitempty"`
	credential  string
	MountedAt   int64  `json:"mountedAt,omitempty"`
	Version     string `json:"version"`
	LastSeen    int64  `json:"lastSeen"`
	UpdateState string `json:"updateState,omitempty"`
}

// Keep the report optional. Older clients omit it, and untrusted input must
// never end up in the operator UI or the SQLite database as free text.
func updateState(h http.Header) string {
	if len(h.Values("X-Space-Update-State")) != 1 {
		return ""
	}
	switch v := h.Get("X-Space-Update-State"); v {
	case "idle", "manual", "checking", "downloading", "ready", "transfer", "files", "deferred", "failed", "trial", "wave":
		return v
	}
	return ""
}

func updateChannel(h http.Header, state string) string {
	if len(h.Values("X-Space-Update-Channel")) == 1 {
		switch v := h.Get("X-Space-Update-Channel"); v {
		case "official", "custom", "manual":
			return v
		}
	}
	if state == "manual" {
		return state
	}
	return ""
}

func updateTarget(h http.Header, channel string, now time.Time) (string, int64) {
	if channel != "custom" && channel != "official" {
		return "", 0
	}
	v := h.Get("X-Space-Update-Version")
	if len(h.Values("X-Space-Update-Version")) != 1 || !versionPattern.MatchString(v) {
		v = ""
	}
	next, err := strconv.ParseInt(h.Get("X-Space-Update-Next"), 10, 64)
	if err != nil || len(h.Values("X-Space-Update-Next")) != 1 || next <= now.UnixMilli() || next > now.Add(24*time.Hour).UnixMilli() {
		next = 0
	}
	return v, next
}

type clientRegistry struct {
	mu          sync.Mutex
	path        string
	db          *sql.DB
	lastCleanup time.Time
}

// Called under mu. A failure to persist telemetry must never prevent access
// to the drive. The next valid report retries opening the registry.
func (s *clientRegistry) open(now time.Time) error {
	if s.db == nil {
		f, e := os.OpenFile(s.path, os.O_CREATE|os.O_RDWR, 0600)
		if e != nil {
			return e
		}
		if e = f.Close(); e != nil {
			return e
		}
		db, e := sql.Open("sqlite", s.path)
		if e != nil {
			return e
		}
		db.SetMaxOpenConns(1)
		if _, e = db.Exec("PRAGMA busy_timeout=1000; PRAGMA secure_delete=ON; " +
			"CREATE TABLE IF NOT EXISTS clients (username TEXT NOT NULL, device BLOB NOT NULL," +
			"version TEXT NOT NULL, last_seen INTEGER NOT NULL, PRIMARY KEY(username,device)) WITHOUT ROWID;" +
			"CREATE INDEX IF NOT EXISTS client_activity ON clients(last_seen);"); e != nil {
			db.Close()
			return e
		}
		for _, column := range []struct{ name, decl string }{
			{"update_state", "TEXT NOT NULL DEFAULT ''"},
			{"mounted_at", "INTEGER NOT NULL DEFAULT 0"},
			{"channel", "TEXT NOT NULL DEFAULT ''"},
			{"available", "TEXT NOT NULL DEFAULT ''"},
			{"next_check", "INTEGER NOT NULL DEFAULT 0"},
			{"credential", "TEXT NOT NULL DEFAULT ''"},
		} {
			var columns int
			e = db.QueryRow("SELECT count(*) FROM pragma_table_info('clients') WHERE name=?", column.name).Scan(&columns)
			if e == nil && columns == 0 {
				_, e = db.Exec("ALTER TABLE clients ADD COLUMN " + column.name + " " + column.decl)
			}
			if e != nil {
				db.Close()
				return e
			}
		}
		s.db = db
	}
	if s.lastCleanup.IsZero() || now.Sub(s.lastCleanup) >= time.Hour {
		if _, err := s.db.Exec("DELETE FROM clients WHERE last_seen<=?", now.Add(-retention).UnixMilli()); err != nil {
			return err
		}
		s.lastCleanup = now
	}
	return nil
}

func (s *clientRegistry) expire(now time.Time) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.db == nil {
		if _, err := os.Stat(s.path); os.IsNotExist(err) {
			return nil
		}
	}
	return s.open(now)
}

func (s *clientRegistry) observe(user string, h http.Header, now time.Time) bool {
	return s.record(user, h, now, "")
}

func (s *clientRegistry) record(user string, h http.Header, now time.Time, credential string) bool {
	version, device := h.Get("X-Space-Version"), h.Get("X-Space-Device")
	if !versionPattern.MatchString(version) || !devicePattern.MatchString(device) || !loginRE.MatchString(user) ||
		len(h.Values("X-Space-Version")) != 1 || len(h.Values("X-Space-Device")) != 1 {
		return false
	}
	// Never persist the raw ID. The same installation cannot be correlated
	// between accounts using the database key alone.
	digest := sha256.Sum256([]byte(user + "\x00" + device))
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.open(now) != nil {
		return false
	}
	var old clientVersion
	state := updateState(h)
	channel := updateChannel(h, state)
	available, next := updateTarget(h, channel, now)
	err := s.db.QueryRow("SELECT version,last_seen,update_state,mounted_at,channel,available,next_check,credential FROM clients WHERE username=? AND device=?", user, digest[:]).Scan(&old.Version, &old.LastSeen, &old.UpdateState, &old.MountedAt, &old.Channel, &old.Available, &old.NextCheck, &old.credential)
	fresh := err == sql.ErrNoRows
	if !fresh && err != nil {
		return false
	}
	mounted := old.MountedAt
	if len(h.Values("X-Space-Mounted")) == 1 && h.Get("X-Space-Mounted") == "1" {
		mounted = now.UnixMilli()
	}
	if mounted-old.MountedAt < heartbeat.Milliseconds() && !fresh && old.Version == version && old.UpdateState == state &&
		old.Channel == channel && old.Available == available && old.credential == credential &&
		old.NextCheck == next && now.UnixMilli()-old.LastSeen < heartbeat.Milliseconds() {
		return false
	}
	// Bound new IDs, spoofed version churn, and aggregate writes per minute.
	if limited("client-write:"+user, 48) || limited("all-client-writes", 512) {
		return false
	}
	tx, err := s.db.Begin()
	if err != nil {
		return false
	}
	defer tx.Rollback()
	if fresh {
		var own, total int
		if tx.QueryRow("SELECT count(*) FROM clients WHERE username=?", user).Scan(&own) != nil {
			return false
		}
		if own >= maxPerMember {
			if _, err = tx.Exec("DELETE FROM clients WHERE username=? AND device=(SELECT device FROM clients WHERE username=? ORDER BY last_seen,device LIMIT 1)", user, user); err != nil {
				return false
			}
		} else if tx.QueryRow("SELECT count(*) FROM clients").Scan(&total) != nil || total >= maxInstallations {
			return false
		}
	}
	_, err = tx.Exec("INSERT INTO clients(username,device,version,last_seen,update_state,mounted_at,channel,available,next_check,credential) VALUES (?,?,?,?,?,?,?,?,?,?) "+
		"ON CONFLICT(username,device) DO UPDATE SET version=excluded.version,last_seen=excluded.last_seen,update_state=excluded.update_state,mounted_at=excluded.mounted_at,"+
		"channel=excluded.channel,available=excluded.available,next_check=excluded.next_check,credential=excluded.credential",
		user, digest[:], version, now.UnixMilli(), state, mounted, channel, available, next, credential)
	// Do not wake every connected drive for a private state transition.
	return err == nil && tx.Commit() == nil && (fresh || old.Version != version)
}

func (s *clientRegistry) versions(now time.Time) map[string][]clientVersion {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.db == nil {
		if _, err := os.Stat(s.path); err != nil {
			return nil
		}
	}
	if s.open(now) != nil {
		return nil
	}
	rows, e := s.db.Query("SELECT username,version,last_seen,update_state,mounted_at,channel,available,next_check,credential,device FROM clients WHERE last_seen>? ORDER BY last_seen DESC,version,device LIMIT ?", now.Add(-retention).UnixMilli(), maxInstallations)
	if e != nil {
		return nil
	}
	defer rows.Close()
	result := map[string][]clientVersion{}
	for rows.Next() {
		var username string
		var c clientVersion
		var digest []byte
		if rows.Scan(&username, &c.Version, &c.LastSeen, &c.UpdateState, &c.MountedAt, &c.Channel, &c.Available, &c.NextCheck, &c.credential, &digest) != nil {
			return nil
		}
		if len(digest) >= 4 {
			c.Code = hex.EncodeToString(digest[:4])
		}
		if c.NextCheck <= now.UnixMilli() {
			c.NextCheck = 0
		}
		if now.UnixMilli()-c.LastSeen > (2 * heartbeat).Milliseconds() {
			c.UpdateState = ""
			c.NextCheck = 0
		}
		result[username] = append(result[username], c)
	}
	if rows.Err() != nil {
		return nil
	}
	return result
}

// Called only after both session and owner checks in the people route.
func addClientVersions(people map[string]any) {
	people["currentVersion"] = ""
	if r := currentRelease(); r != nil {
		people["currentVersion"] = r.manifest.Version
	}
	versions := installations.versions(time.Now())
	members, _ := people["members"].([]map[string]any)
	for _, m := range members {
		clients := versions[field(m, "username")]
		if clients == nil {
			clients = []clientVersion{}
		}
		m["clients"] = clients
	}
}
