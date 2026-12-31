package main

import (
	"crypto/pbkdf2"
	"crypto/sha256"
	"crypto/subtle"
	"database/sql"
	"encoding/json"
	"errors"
	"io"
	"mime"
	"net/http"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"time"
	"unicode"
	"unicode/utf8"
)

// Outgoing links never expose a DAV path or credentials. The file is immutable
// after publish. A random ID in the URL fragment is the bearer capability.
type sendLink struct {
	ID        string `json:"id"`
	Name      string `json:"name"`
	Size      int64  `json:"size"`
	Offset    int64  `json:"offset"`
	Expires   int64  `json:"expires"`
	Limit     int    `json:"limit"`
	Downloads int    `json:"downloads"`
	Ready     bool   `json:"ready"`
	Protected bool   `json:"protected"`
	owner     string
	verifier  []byte
	updated   int64
}
type sendArgs struct {
	ID, Name, Password, Grant string
	Size                      int64
	Hours, Limit              int
	DeleteFirst               bool
}
type sendGrant struct {
	id    string
	until time.Time
}
type sendStore struct {
	mu               sync.Mutex
	db               *sql.DB
	dir              string
	capacity, budget int64
	writing          map[string]bool
	grants           map[string]sendGrant
	active           map[string]int
}

var outgoing sendStore

// Keep revocation, progress checks and uploads usable while many recipients
// download the same large file. These fit inside the shared API slot budget.
var sendReads = make(chan struct{}, 48)
var sendWrites = make(chan struct{}, 48)
var sendControls = make(chan struct{}, 24)
var sendPublic = make(chan struct{}, 16)
var sendDerive = make(chan struct{}, 4)
var sendGone = problem{410, "Ссылка закрыта или срок её действия истёк."}
var sendSpace = problem{507, "В Space Drop недостаточно места. Закройте старые ссылки или обратитесь к владельцу сервера."}
var sendMismatch = problem{409, "Позиция загрузки изменилась. Обновите состояние файла."}

func (s *sendStore) init() error {
	if s.db != nil {
		return nil
	}
	if s.dir == "" {
		s.dir = filepath.Join(env("SPACE_SPOOL", "/spool"), "send")
	}
	s.capacity, _ = strconv.ParseInt(env("SPACE_SEND_MAX_BYTES", "137438953472"), 10, 64)
	s.budget, _ = strconv.ParseInt(env("SPACE_SEND_USER_BYTES", "103079215104"), 10, 64)
	if s.capacity <= 0 || s.capacity > 1<<55 || s.budget <= 0 || s.budget > 1<<55 {
		return problem{403, "Space Drop отключён на сервере."}
	}
	if e := os.MkdirAll(s.dir, 0700); e != nil {
		return e
	}
	if fi, e := os.Lstat(s.dir); e != nil || !fi.IsDir() {
		return sendSpace
	}
	file := filepath.Join(s.dir, "index.sqlite3")
	f, e := os.OpenFile(file, os.O_CREATE|os.O_RDWR, 0600)
	if e != nil {
		return e
	}
	f.Close()
	db, e := sql.Open("sqlite", file)
	if e != nil {
		return e
	}
	db.SetMaxOpenConns(1)
	if _, e = db.Exec(`PRAGMA busy_timeout=5000; PRAGMA synchronous=FULL; PRAGMA secure_delete=ON;
 CREATE TABLE IF NOT EXISTS outgoing(id TEXT PRIMARY KEY, owner TEXT NOT NULL,name TEXT NOT NULL,size INTEGER NOT NULL,
 position INTEGER NOT NULL, updated INTEGER NOT NULL, expires INTEGER NOT NULL, cap INTEGER NOT NULL,
 downloads INTEGER NOT NULL, ready INTEGER NOT NULL,verifier BLOB NOT NULL, revoked INTEGER NOT NULL DEFAULT 0);
 CREATE INDEX IF NOT EXISTS by_owner ON outgoing(owner,updated);`); e != nil {
		db.Close()
		return e
	}
	s.db = db
	s.writing = map[string]bool{}
	s.grants = map[string]sendGrant{}
	s.active = map[string]int{}
	return nil
}
func (s *sendStore) path(id string) string { return filepath.Join(s.dir, id+".data") }

const sendCols = "SELECT id,owner,name,size,position,updated,expires,cap,downloads,ready,verifier FROM outgoing"

func scanSend(row interface{ Scan(...any) error }) (v sendLink, e error) {
	e = row.Scan(&v.ID, &v.owner, &v.Name, &v.Size, &v.Offset, &v.updated, &v.Expires, &v.Limit, &v.Downloads, &v.Ready, &v.verifier)
	v.Protected = len(v.verifier) != 0
	if errors.Is(e, sql.ErrNoRows) {
		e = sendGone
	}
	return
}
func (v sendLink) expired(now int64) bool {
	return (v.Expires != 0 && v.Expires <= now) || (!v.Ready && v.updated <= now-int64((24*time.Hour)/time.Millisecond))
}
func (s *sendStore) lookup(id string) (sendLink, error) {
	if !dropID.MatchString(id) {
		return sendLink{}, sendGone
	}
	v, e := scanSend(s.db.QueryRow(sendCols+" WHERE id=? AND revoked=0", id))
	if e == nil && v.expired(time.Now().UnixMilli()) {
		return v, sendGone
	}
	return v, e
}
func (s *sendStore) remove(id string) error {
	if !dropID.MatchString(id) {
		return bad
	}
	if _, e := s.db.Exec("UPDATE outgoing SET revoked=1 WHERE id=?", id); e != nil {
		return e
	}
	if s.writing[id] || s.active[id] > 0 {
		return nil
	}
	if e := os.Remove(s.path(id)); e != nil && !os.IsNotExist(e) {
		return e
	}
	_, e := s.db.Exec("DELETE FROM outgoing WHERE id=?", id)
	return e
}
func sendCleanup(now time.Time) {
	s := &outgoing
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.db == nil {
		if _, e := os.Stat(filepath.Join(env("SPACE_SPOOL", "/spool"), "send", "index.sqlite3")); e != nil {
			return
		}
		if s.init() != nil {
			return
		}
	}
	s.cleanup(now)
}
func (s *sendStore) cleanup(now time.Time) {
	for k, v := range s.grants {
		if !now.Before(v.until) {
			delete(s.grants, k)
		}
	}
	rows, e := s.db.Query("SELECT id FROM outgoing WHERE revoked=1 OR (expires>0 AND expires<=?) OR (ready=0 AND updated<=?) OR (cap>0 AND downloads>=cap) LIMIT 512", now.UnixMilli(), now.Add(-24*time.Hour).UnixMilli())
	if e != nil {
		return
	}
	var expired []string
	for rows.Next() {
		var id string
		if rows.Scan(&id) == nil && s.active[id] == 0 {
			expired = append(expired, id)
		}
	}
	rows.Close()
	for _, id := range expired {
		_ = s.remove(id)
	}
}

func sendPassword(password, id string) ([]byte, error) {
	if len(password) > 256 {
		return nil, bad
	}
	select {
	case sendDerive <- struct{}{}:
		defer func() { <-sendDerive }()
	default:
		return nil, slow
	}
	return pbkdf2.Key(sha256.New, password, []byte(id), 600000, 32)
}
func validSendName(name string) bool {
	return name != "" && len(name) <= 255 && utf8.ValidString(name) && strings.TrimSpace(name) == name && !strings.HasSuffix(name, ".") && !memberDevice.MatchString(name) &&
		!strings.ContainsAny(name, "\\/:*?\"<>|") && strings.IndexFunc(name, func(c rune) bool { return unicode.IsControl(c) || unicode.In(c, unicode.Cf) }) < 0
}
func (s *sendStore) create(user string, a sendArgs) (sendLink, error) {
	if !validSendName(a.Name) || a.Size < 0 || a.Limit < 0 || a.Limit > 10000 || a.Hours != 0 && a.Hours != 1 && a.Hours != 24 && a.Hours != 168 {
		return sendLink{}, bad
	}
	if a.DeleteFirst {
		a.Limit = 1
	}
	v := sendLink{ID: token(), Name: a.Name, Size: a.Size, Limit: a.Limit, owner: user, verifier: []byte{}}
	if a.Password != "" {
		hash, e := sendPassword(a.Password, v.ID)
		if e != nil {
			return v, e
		}
		v.Protected = true
		v.verifier = hash
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	now := time.Now()
	v.updated = now.UnixMilli()
	if a.Hours > 0 {
		v.Expires = now.Add(time.Duration(a.Hours) * time.Hour).UnixMilli()
	}
	var total, remaining, mine int64
	var count, userCount int
	if e := s.db.QueryRow("SELECT COALESCE(SUM(size),0),COALESCE(SUM(size-position),0),COALESCE(SUM(CASE WHEN owner=? THEN size ELSE 0 END),0),COUNT(*),COUNT(CASE WHEN owner=? THEN 1 END) FROM outgoing", user, user).Scan(&total, &remaining, &mine, &count, &userCount); e != nil {
		return v, e
	}
	if count >= 4096 || userCount >= 128 || v.Size > s.capacity-total || v.Size > s.budget-mine || !enoughSpace(s.dir, remaining+v.Size) {
		return v, sendSpace
	}
	_, e := s.db.Exec("INSERT INTO outgoing(id,owner,name,size,position,updated,expires,cap,downloads,ready,verifier) VALUES(?,?,?,?,0,?,?,?,0,0,?)", v.ID, user, v.Name, v.Size, v.updated, v.Expires, v.Limit, v.verifier)
	if e != nil {
		return v, e
	}
	f, e := os.OpenFile(s.path(v.ID), os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
	if e != nil {
		_, _ = s.db.Exec("DELETE FROM outgoing WHERE id=?", v.ID)
		return v, e
	}
	if e = f.Close(); e == nil {
		e = syncArchiveDir(s.dir)
	}
	if e != nil {
		_ = s.remove(v.ID)
	}
	return v, e
}
func (s *sendStore) list(user string) ([]sendLink, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	rows, e := s.db.Query(sendCols+" WHERE owner=? AND revoked=0 ORDER BY updated DESC LIMIT 128", user)
	if e != nil {
		return nil, e
	}
	defer rows.Close()
	items := []sendLink{}
	for rows.Next() {
		v, e := scanSend(rows)
		if e != nil {
			return nil, e
		}
		if !v.expired(time.Now().UnixMilli()) {
			items = append(items, v)
		}
	}
	return items, rows.Err()
}
func (s *sendStore) part(user, id string, at, n int64, reader io.Reader) (sendLink, error) {
	if n < 1 || n > 8<<20 {
		return sendLink{}, bad
	}
	s.mu.Lock()
	v, e := s.lookup(id)
	if e == nil && v.owner != user {
		e = sendGone
	}
	if e == nil && (s.writing[id] || v.Ready || at != v.Offset || n > v.Size-at) {
		e = sendMismatch
	}
	if e == nil && !enoughSpace(s.dir, n) {
		e = sendSpace
	}
	if e == nil {
		s.writing[id] = true
	}
	s.mu.Unlock()
	if e != nil {
		return v, e
	}
	defer func() { s.mu.Lock(); delete(s.writing, id); s.mu.Unlock() }()
	f, e := os.OpenFile(s.path(id), os.O_WRONLY, 0600)
	if e != nil {
		return v, e
	}
	defer f.Close()
	if e = f.Truncate(at); e != nil {
		return v, e
	}
	if _, e = f.Seek(at, io.SeekStart); e != nil {
		return v, e
	}
	buf := dropBuffers.Get().(*[128 << 10]byte)
	defer dropBuffers.Put(buf)
	count, e := io.CopyBuffer(f, io.LimitReader(reader, n), buf[:])
	if e != nil || count != n {
		_ = f.Truncate(at)
		return v, sendMismatch
	}
	if e = f.Sync(); e != nil {
		return v, e
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if _, e = s.lookup(id); e != nil {
		return v, e
	}
	v.Offset += n
	_, e = s.db.Exec("UPDATE outgoing SET position=?,updated=? WHERE id=?", v.Offset, time.Now().UnixMilli(), id)
	return v, e
}
func (s *sendStore) manage(user, op, id string) (sendLink, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	v, e := s.lookup(id)
	if e != nil {
		return v, e
	}
	if v.owner != user {
		return v, sendGone
	}
	switch op {
	case "resume":
		return v, nil
	case "revoke":
		return v, s.remove(id)
	case "finish":
		if v.Ready {
			return v, nil
		}
		if s.writing[id] || v.Size != v.Offset {
			return v, sendMismatch
		}
		if st, e := os.Stat(s.path(id)); e != nil || !st.Mode().IsRegular() || st.Size() != v.Size {
			return v, sendMismatch
		}
		_, e = s.db.Exec("UPDATE outgoing SET ready=1,updated=? WHERE id=?", time.Now().UnixMilli(), id)
		if e == nil {
			v.Ready = true
			inboxNote(user, "Space Drop · Файл готов", v.Name)
		}
		return v, e
	default:
		return v, bad
	}
}
func sendAllowed(user string) bool {
	_, writer := sendAccount(user)
	return writer
}
func sendAccount(user string) (bool, bool) {
	cfg, e := memberReadConfig()
	if e != nil {
		return false, false
	}
	roles, known := cfg.users[user]
	for _, role := range roles {
		if role == "write" {
			return true, true
		}
	}
	return known, false
}
func (s *sendStore) status(a sendArgs, ip string) (any, error) {
	s.mu.Lock()
	v, e := s.lookup(a.ID)
	g := s.grants[a.Grant]
	s.mu.Unlock()
	if e != nil {
		return nil, e
	}
	if !sendAllowed(v.owner) {
		return nil, sendGone
	}
	if v.Limit > 0 && v.Downloads >= v.Limit {
		return nil, sendGone
	}
	if v.Protected && (g.id != a.ID || !time.Now().Before(g.until)) {
		if a.Password == "" {
			return map[string]bool{"needsPassword": true}, nil
		}
		if limited("send-pass:"+ip+":"+v.ID, 12) || limited("send-pass:"+v.ID, 90) {
			return nil, slow
		}
		pwd, e := sendPassword(a.Password, v.ID)
		if e != nil {
			return nil, e
		}
		if subtle.ConstantTimeCompare(v.verifier, pwd) != 1 {
			return nil, problem{401, "Пароль не подошёл."}
		}
		s.mu.Lock()
		if len(s.grants) >= 4096 {
			s.mu.Unlock()
			return nil, slow
		}
		a.Grant = token()
		s.grants[a.Grant] = sendGrant{a.ID, time.Now().Add(time.Hour)}
		s.mu.Unlock()
	}
	return map[string]any{"item": v, "grant": a.Grant}, nil
}

// Reserve a download before serving the first byte. On an interrupted response
// refund it, but never silently add a second slot after an ambiguous restart.
func (s *sendStore) startDownload(id, grant string) (sendLink, *os.File, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	v, e := s.lookup(id)
	if e != nil {
		return v, nil, e
	}
	if !v.Ready {
		return v, nil, sendMismatch
	}
	if v.Protected {
		g := s.grants[grant]
		if g.id != id || !time.Now().Before(g.until) {
			return v, nil, denied
		}
	}
	if v.Limit > 0 && v.Downloads >= v.Limit {
		return v, nil, sendGone
	}
	if !sendAllowed(v.owner) {
		return v, nil, sendGone
	}
	f, e := os.Open(s.path(id))
	if e != nil {
		return v, nil, e
	}
	st, e := f.Stat()
	if e != nil || !st.Mode().IsRegular() || st.Size() != v.Size {
		f.Close()
		return v, nil, sendGone
	}
	if _, e = s.db.Exec("UPDATE outgoing SET downloads=downloads+1 WHERE id=?", id); e != nil {
		f.Close()
		return v, nil, e
	}
	s.active[id]++
	return v, f, nil
}
func (s *sendStore) endDownload(v sendLink, ok bool) {
	s.mu.Lock()
	s.active[v.ID]--
	if !ok {
		_, _ = s.db.Exec("UPDATE outgoing SET downloads=MAX(downloads-1,0) WHERE id=?", v.ID)
	}
	if s.active[v.ID] == 0 {
		delete(s.active, v.ID)
		latest, e := s.lookup(v.ID)
		if e == sendGone || e == nil && latest.Limit > 0 && latest.Downloads >= latest.Limit {
			_ = s.remove(v.ID)
		}
	}
	s.mu.Unlock()
	if ok {
		inboxNote(v.owner, "Space Drop · Файл передан", v.Name)
	}
}
func (s *sendStore) download(w http.ResponseWriter, r *http.Request) error {
	r.Body = http.MaxBytesReader(w, r.Body, 2048)
	if r.ParseForm() != nil {
		return bad
	}
	controller := http.NewResponseController(w)
	_ = controller.SetReadDeadline(time.Time{})
	id := r.PostForm.Get("id")
	v, f, e := s.startDownload(id, r.PostForm.Get("grant"))
	if e != nil {
		return e
	}
	ok := false
	defer func() { f.Close(); s.endDownload(v, ok) }()
	w.Header().Set("Content-Type", "application/octet-stream")
	w.Header().Set("Content-Length", strconv.FormatInt(v.Size, 10))
	w.Header().Set("Content-Disposition", mime.FormatMediaType("attachment", map[string]string{"filename": v.Name}))
	w.Header().Set("Content-Security-Policy", "sandbox; default-src 'none'; frame-ancestors 'none'")
	w.Header().Set("Cross-Origin-Resource-Policy", "same-origin")
	_ = controller.SetWriteDeadline(time.Now().Add(2 * time.Minute))
	defer controller.SetWriteDeadline(time.Time{})
	w.WriteHeader(200)
	buf := dropBuffers.Get().(*[128 << 10]byte)
	defer dropBuffers.Put(buf)
	check := time.Now().Add(time.Second)
	left := v.Size
	for left > 0 {
		if r.Context().Err() != nil {
			return nil
		}
		if time.Now().After(check) {
			_ = controller.SetWriteDeadline(time.Now().Add(2 * time.Minute))
			s.mu.Lock()
			_, e = s.lookup(id)
			s.mu.Unlock()
			if e != nil {
				return nil
			}
			check = time.Now().Add(time.Second)
		}
		n, e := f.Read(buf[:min(left, int64(len(buf)))])
		if e != nil || n == 0 {
			return nil
		}
		sent, e := w.Write(buf[:n])
		if e != nil || sent != n {
			return nil
		}
		left -= int64(sent)
	}
	ok = r.Context().Err() == nil
	return nil
}
func sendAPI(w http.ResponseWriter, r *http.Request, op string) error {
	return outgoing.api(w, r, op)
}
func (s *sendStore) api(w http.ResponseWriter, r *http.Request, op string) error {
	if r.Method != "POST" || op != "download" && r.Header.Get("X-Space") != "1" {
		return denied
	}
	if origin := r.Header.Get("Origin"); origin != "" && origin != "https://"+domain {
		return denied
	}
	if r.Header.Get("Sec-Fetch-Site") == "cross-site" {
		return denied
	}
	ip := clientIP(r)
	if op == "status" || op == "download" {
		if limited("send-public:"+ip, 3600) {
			return slow
		}
	} else if op != "part" && limited("send-user:"+ip, 2400) {
		return slow
	}
	pool, timeout := sendControls, 20*time.Second
	switch op {
	case "download":
		pool = sendReads
	case "status":
		pool = sendPublic
	case "part":
		pool, timeout = sendWrites, 5*time.Minute
	}
	select {
	case pool <- struct{}{}:
		defer func() { <-pool }()
	default:
		return slow
	}
	controller := http.NewResponseController(w)
	_ = controller.SetReadDeadline(time.Now().Add(timeout))
	defer controller.SetReadDeadline(time.Time{})
	s.mu.Lock()
	e := s.init()
	s.mu.Unlock()
	if e != nil {
		return e
	}
	if op == "download" {
		return s.download(w, r)
	}
	var a sendArgs
	if op != "part" {
		raw, e := io.ReadAll(http.MaxBytesReader(w, r.Body, 4096))
		if e != nil || !utf8.Valid(raw) || json.Unmarshal(raw, &a) != nil {
			return bad
		}
	}
	var out any
	if op == "status" {
		out, e = s.status(a, ip)
	} else {
		user, pw, ok := r.BasicAuth()
		if !ok {
			return unauth
		}
		// Limit failed logins on every route, including raw parts. A healthy
		// multi-GiB stream must not spend that budget for every 8 MiB.
		key := "send-auth:" + ip
		if limited(key, 180) {
			return slow
		}
		if e = authenticate(r, credentials{u: user, p: pw}); e != nil {
			return e
		}
		known, writer := sendAccount(user)
		if !known || !writer && op != "revoke" && op != "list" {
			return denied
		}
		authMu.Lock()
		if v, ok := attempts[key]; ok && v.n > 0 {
			v.n--
			attempts[key] = v
		}
		authMu.Unlock()
		switch op {
		case "create":
			if limited("send-create:"+user, 60) {
				return slow
			}
			out, e = s.create(user, a)
		case "list":
			items, err := s.list(user)
			out = map[string]any{"items": items}
			e = err
		case "resume", "finish", "revoke":
			out, e = s.manage(user, op, a.ID)
		case "part":
			at, err := strconv.ParseInt(r.Header.Get("X-Space-Offset"), 10, 64)
			if err != nil || at < 0 {
				return bad
			}
			out, e = s.part(user, r.Header.Get("X-Space-Send"), at, r.ContentLength, r.Body)
		default:
			return bad
		}
	}
	if e != nil {
		return e
	}
	respond(w, 200, out)
	return nil
}
