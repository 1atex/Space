package main

import (
	"bytes"
	"crypto/aes"
	"crypto/cipher"
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"database/sql"
	"encoding/base32"
	"encoding/base64"
	"errors"
	"image/png"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"time"

	"github.com/pquerna/otp/totp"
)

// Cookie issuance and factor changes share a lock. Regular DAV requests
// only consult a map of logins, without a database read.
type mfaSetup struct {
	login, secret string
	expires       time.Time
}
type mfaStore struct {
	sync.RWMutex
	db        *sql.DB
	aead      cipher.AEAD
	protected map[string]bool
	setup     map[string]mfaSetup
	recovered map[string]time.Time
}

var mfa *mfaStore
var mfaChallenge = problem{428, "Введите код из приложения или резервный код."}
var mfaIncorrect = problem{400, "Код не подошёл или уже использован. Попробуйте новый код."}
var mfaPassword = problem{400, "Проверьте пароль от аккаунта."}
var mfaExpired = problem{409, "Начните настройку заново. Срок подтверждения истёк."}

func initMFA(file string) error {
	keyPath := filepath.Join(filepath.Dir(file), "mfa.key")
	_, e := os.Stat(file)
	fresh := errors.Is(e, os.ErrNotExist)
	if e != nil && !fresh {
		return e
	}
	if fresh {
		key := make([]byte, 32)
		if _, e = rand.Read(key); e != nil {
			return e
		}
		// Losing just the database or just the key must not silently disable MFA.
		f, err := os.OpenFile(keyPath, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
		if err != nil {
			return err
		}
		_, e = f.Write(key)
		if e == nil {
			e = f.Sync()
		}
		closeErr := f.Close()
		if e != nil {
			return e
		}
		if closeErr != nil {
			return closeErr
		}
		dbFile, err := os.OpenFile(file, os.O_CREATE|os.O_EXCL|os.O_RDWR, 0600)
		if err != nil {
			return err
		}
		if err = dbFile.Close(); err != nil {
			return err
		}
	}
	key, e := os.ReadFile(keyPath)
	if e != nil || len(key) != 32 {
		return errors.New("missing or invalid mfa.key")
	}
	block, e := aes.NewCipher(key)
	if e != nil {
		return e
	}
	aead, e := cipher.NewGCMWithRandomNonce(block)
	if e != nil {
		return e
	}
	db, e := sql.Open("sqlite", file)
	if e != nil {
		return e
	}
	db.SetMaxOpenConns(1)
	installed := false
	defer func() {
		if !installed {
			db.Close()
		}
	}()
	if _, e = db.Exec("PRAGMA busy_timeout=5000;PRAGMA secure_delete=ON;PRAGMA foreign_keys=ON;PRAGMA synchronous=FULL"); e != nil {
		return e
	}
	if fresh {
		if _, e = db.Exec("CREATE TABLE keycheck(proof BLOB NOT NULL);" +
			"CREATE TABLE factors(login TEXT PRIMARY KEY, secret BLOB NOT NULL, last_step INTEGER NOT NULL);" +
			"CREATE TABLE recovery(login TEXT NOT NULL REFERENCES factors(login) ON DELETE CASCADE, digest BLOB NOT NULL, PRIMARY KEY(login,digest));"); e != nil {
			return e
		}
		if _, e = db.Exec("INSERT INTO keycheck(proof) VALUES(?)", aead.Seal(nil, nil, nil, []byte("space-mfa-v1"))); e != nil {
			return e
		}
	}
	var proof []byte
	if e = db.QueryRow("SELECT proof FROM keycheck").Scan(&proof); e != nil {
		return e
	}
	if _, e = aead.Open(nil, nil, proof, []byte("space-mfa-v1")); e != nil {
		return errors.New("mfa.key does not match database")
	}
	if _, e = db.Exec(browserSchema); e != nil {
		return e
	}
	rows, e := db.Query("SELECT login FROM factors")
	if e != nil {
		return e
	}
	defer rows.Close()
	users := map[string]bool{}
	for rows.Next() {
		var u string
		if e = rows.Scan(&u); e != nil {
			return e
		}
		users[u] = true
	}
	if e = rows.Err(); e != nil {
		return e
	}
	mfa = &mfaStore{db: db, aead: aead, protected: users, setup: map[string]mfaSetup{}, recovered: map[string]time.Time{}}
	installed = true
	return nil
}

// Device credentials must have passed devices.resolve before the gate.
func mfaGate(w http.ResponseWriter, r *http.Request, device bool) error {
	if device || mfa == nil || len(r.Header.Values("Authorization")) == 0 {
		return nil
	}
	u, _, ok := r.BasicAuth()
	if !ok || len(r.Header.Values("Authorization")) != 1 || !loginRE.MatchString(u) {
		return unauth
	}
	mfa.RLock()
	enrolled := mfa.protected[u]
	mfa.RUnlock()
	if enrolled {
		w.Header().Set("X-Space-MFA", "required")
		return problem{403, "Включена двухфакторная защита. Подключите ПК через браузер."}
	}
	return nil
}

func mfaDAVRead(r *http.Request) bool {
	switch r.Method {
	case "GET", "HEAD", "PROPFIND", "OPTIONS":
	default:
		return false
	}
	p := r.URL.Path
	if p == "/" {
		return r.Method == "PROPFIND" || r.Method == "OPTIONS" || r.Header.Get("Authorization") != ""
	}
	if !validPath(strings.TrimSuffix(p, "/"), false) {
		return false
	}
	switch strings.ToLower(strings.SplitN(p[1:], "/", 2)[0]) {
	case "space", "_space", "web", "static", "api", "openapi":
		return false
	}
	return true
}

func mfaAllowed() bool { return os.Getenv("SPACE_MFA_ENABLED") == "1" }
func mfaRate(r *http.Request, u string) bool {
	return limited("mfa-user:"+u, 12) || limited("mfa-source:"+clientIP(r), 150)
}
func mfaDigest(u, v string) []byte {
	sum := sha256.Sum256([]byte("space-recovery-v1\x00" + u + "\x00" + v))
	return sum[:]
}
func mfaStep(secret, passcode string, now time.Time, last int64) (int64, error) {
	if len(passcode) != 6 {
		return 0, mfaIncorrect
	}
	for _, delta := range []int64{0, -1, 1} {
		step := now.Unix()/30 + delta
		if step <= last {
			continue
		}
		expected, e := totp.GenerateCode(secret, time.Unix(step*30, 0))
		if e != nil {
			return 0, e
		}
		if subtle.ConstantTimeCompare([]byte(passcode), []byte(expected)) == 1 {
			return step, nil
		}
	}
	return 0, mfaIncorrect
}

// Persist the consumed timestep or remove exactly one recovery code before
// permitting a login or settings change.
func (s *mfaStore) verify(tx *sql.Tx, user, otp string, now time.Time) (bool, error) {
	otp = strings.ToUpper(strings.ReplaceAll(strings.ReplaceAll(strings.TrimSpace(otp), "-", ""), " ", ""))
	if len(otp) == 16 {
		res, e := tx.Exec("DELETE FROM recovery WHERE login=? AND digest=?", user, mfaDigest(user, otp))
		if e != nil {
			return false, e
		}
		if n, e := res.RowsAffected(); e != nil || n != 1 {
			return false, mfaIncorrect
		}
		return true, nil
	}
	if len(otp) != 6 {
		return false, mfaIncorrect
	}
	var sealed []byte
	var last int64
	if e := tx.QueryRow("SELECT secret,last_step FROM factors WHERE login=?", user).Scan(&sealed, &last); e != nil {
		return false, e
	}
	secret, e := s.aead.Open(nil, nil, sealed, []byte(user))
	if e != nil {
		return false, e
	}
	step, e := mfaStep(string(secret), otp, now, last)
	if e != nil {
		return false, e
	}
	res, e := tx.Exec("UPDATE factors SET last_step=? WHERE login=? AND last_step<?", step, user, step)
	if e != nil {
		return false, e
	}
	if n, e := res.RowsAffected(); e != nil || n != 1 {
		return false, mfaIncorrect
	}
	return false, nil
}

func (s *mfaStore) cleanup(now time.Time) {
	for id, p := range s.setup {
		if !p.expires.After(now) {
			delete(s.setup, id)
		}
	}
	for id, t := range s.recovered {
		if !t.After(now) {
			delete(s.recovered, id)
		}
	}
}

func mfaSession(w http.ResponseWriter, r *http.Request, c credentials, d map[string]any) error {
	s := mfa
	if s == nil {
		return session(w, r, c, false)
	}
	s.Lock()
	defer s.Unlock()
	now := time.Now()
	s.cleanup(now)
	recovered := false
	if s.protected[c.u] {
		otp := field(d, "otp")
		if otp == "" {
			return mfaChallenge
		}
		if mfaRate(r, c.u) {
			return slow
		}
		tx, e := s.db.Begin()
		if e != nil {
			return e
		}
		defer tx.Rollback()
		recovered, e = s.verify(tx, c.u, otp, now)
		if e != nil {
			return e
		}
		if e = tx.Commit(); e != nil {
			return e
		}
	}
	if e := session(w, r, c, !recovered && field(d, "remember") == "yes"); e != nil {
		return e
	}
	if recovered {
		// A user with only one recovery code left can still rotate credentials.
		for _, ck := range (&http.Response{Header: w.Header()}).Cookies() {
			if ck.Name == cookieName && ck.Value != "" {
				s.recovered[ck.Value] = now.Add(5 * time.Minute)
			}
		}
	}
	return nil
}

// Settings require an authenticated browser session. Pairing credentials
// alone never suffice to set, reset or remove the factor.
func mfaAPI(w http.ResponseWriter, r *http.Request, op string, d map[string]any) error {
	s := mfa
	if s == nil {
		return denied
	}
	id := sid(r)
	authMu.Lock()
	c := sessions[id]
	authMu.Unlock()
	if c.u == "" || time.Now().After(c.until) {
		return unauth
	}
	if limited("mfa-settings:"+c.u, 35) {
		return slow
	}
	if e := authenticate(r, c); e != nil {
		return e
	}
	if op == "mfa-status" && r.Method == "GET" {
		s.RLock()
		enabled, recovered := s.protected[c.u], s.recovered[id].After(time.Now())
		s.RUnlock()
		var count int
		if enabled {
			if e := s.db.QueryRow("SELECT count(*) FROM recovery WHERE login=?", c.u).Scan(&count); e != nil {
				return e
			}
		}
		respond(w, 200, map[string]any{"enabled": enabled, "available": mfaAllowed(), "remaining": count, "recovered": recovered})
		return nil
	}
	if r.Method != "POST" || r.Header.Get("X-Space") != "1" {
		return denied
	}
	if mfaRate(r, c.u) {
		return slow
	}
	if op != "mfa-confirm" && subtle.ConstantTimeCompare([]byte(c.p), []byte(field(d, "password"))) != 1 {
		return mfaPassword
	}
	var result any
	var e error
	if op == "mfa-start" {
		if !mfaAllowed() {
			return denied
		}
		result, e = s.start(id, c.u)
	} else {
		result, e = s.change(w, r, id, c, op, field(d, "otp"))
	}
	if e != nil {
		return e
	}
	respond(w, 200, result)
	return nil
}

func (s *mfaStore) start(id, user string) (any, error) {
	s.RLock()
	enabled := s.protected[user]
	s.RUnlock()
	if enabled {
		return nil, denied
	}
	key, e := totp.Generate(totp.GenerateOpts{Issuer: "Space", AccountName: user + "@" + domain, SecretSize: 20})
	if e != nil {
		return nil, e
	}
	image, e := key.Image(260, 260)
	if e != nil {
		return nil, e
	}
	var out bytes.Buffer
	if e = png.Encode(&out, image); e != nil {
		return nil, e
	}
	s.Lock()
	defer s.Unlock()
	now := time.Now()
	s.cleanup(now)
	if s.protected[user] {
		return nil, denied
	}
	if len(s.setup) >= 256 {
		return nil, slow
	}
	s.setup[id] = mfaSetup{user, key.Secret(), now.Add(10 * time.Minute)}
	return map[string]any{"secret": key.Secret(), "qr": base64.StdEncoding.EncodeToString(out.Bytes())}, nil
}

func (s *mfaStore) change(w http.ResponseWriter, r *http.Request, id string, c credentials, op, code string) (any, error) {
	s.Lock()
	defer s.Unlock()
	now := time.Now()
	s.cleanup(now)
	authMu.Lock()
	current := sessions[id]
	authMu.Unlock()
	if current.u != c.u || now.After(current.until) {
		return nil, unauth
	}
	tx, e := s.db.Begin()
	if e != nil {
		return nil, e
	}
	defer tx.Rollback()
	switch op {
	case "mfa-confirm":
		if s.protected[c.u] || !mfaAllowed() {
			return nil, denied
		}
		p, ok := s.setup[id]
		if !ok || p.login != c.u {
			return nil, mfaExpired
		}
		step, e := mfaStep(p.secret, strings.TrimSpace(code), now, 0)
		if e != nil {
			return nil, e
		}
		secret := s.aead.Seal(nil, nil, []byte(p.secret), []byte(c.u))
		if _, e = tx.Exec("INSERT INTO factors(login,secret,last_step) VALUES(?,?,?)", c.u, secret, step); e != nil {
			return nil, e
		}
	case "mfa-disable", "mfa-recovery":
		if !s.protected[c.u] {
			return nil, denied
		}
		if !s.recovered[id].After(now) {
			if _, e = s.verify(tx, c.u, code, now); e != nil {
				return nil, e
			}
		}
		if _, e = tx.Exec("DELETE FROM recovery WHERE login=?", c.u); e != nil {
			return nil, e
		}
		if op == "mfa-disable" {
			if _, e = tx.Exec("DELETE FROM factors WHERE login=?", c.u); e != nil {
				return nil, e
			}
		}
	default:
		return nil, bad
	}
	var codes []string
	if op != "mfa-disable" {
		for i := 0; i < 8; i++ {
			var raw [10]byte
			if _, e = rand.Read(raw[:]); e != nil {
				return nil, e
			}
			v := base32.StdEncoding.EncodeToString(raw[:])
			if _, e = tx.Exec("INSERT INTO recovery(login,digest) VALUES(?,?)", c.u, mfaDigest(c.u, v)); e != nil {
				return nil, e
			}
			codes = append(codes, v[:4]+"-"+v[4:8]+"-"+v[8:12]+"-"+v[12:])
		}
	}
	if _, e = tx.Exec("DELETE FROM browser_sessions WHERE login=?", c.u); e != nil {
		return nil, e
	}
	if e = tx.Commit(); e != nil {
		return nil, e
	}
	if op == "mfa-disable" {
		delete(s.protected, c.u)
	} else {
		s.protected[c.u] = true
	}
	authMu.Lock()
	for k, entry := range sessions {
		if entry.u == c.u {
			delete(sessions, k)
			delete(s.recovered, k)
			delete(s.setup, k)
		}
	}
	authMu.Unlock()
	if e := session(w, r, c, false); e != nil {
		return nil, e
	}
	return map[string]any{"enabled": op != "mfa-disable", "codes": codes}, nil
}
