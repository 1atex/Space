package main

import (
	"context"
	"crypto/aes"
	"crypto/cipher"
	"crypto/rand"
	"database/sql"
	"encoding/hex"
	"errors"
	"fmt"
	"math/big"
	"net/http"
	"os"
	"strings"
	"sync"
	"time"
)

const devicePrefix = "space.device.v1."

type deviceRequest struct {
	proof, code, login, secret string
	attempts                   int
	expiry                     time.Time
}
type deviceStore struct {
	sync.Mutex
	requests map[string]deviceRequest
	activity map[string]clientVersion
	path     string
	db       *sql.DB
}

var devices = &deviceStore{requests: map[string]deviceRequest{}, path: "secrets/devices.sqlite3"}

func (s *deviceStore) open() error {
	if s.db != nil {
		return nil
	}
	f, e := os.OpenFile(s.path, os.O_CREATE|os.O_RDWR, 0600)
	if e != nil {
		return e
	}
	f.Close()
	db, e := sql.Open("sqlite", s.path)
	if e != nil {
		return e
	}
	db.SetMaxOpenConns(1)
	if _, e = db.Exec("PRAGMA busy_timeout=5000; CREATE TABLE IF NOT EXISTS devices(id TEXT PRIMARY KEY, login TEXT NOT NULL, created INTEGER NOT NULL, sealed BLOB NOT NULL);" + groupDeviceSchema); e != nil {
		db.Close()
		return e
	}
	s.db = db
	return nil
}
func (s *deviceStore) expire(now time.Time) {
	s.Lock()
	defer s.Unlock()
	for id, v := range s.activity {
		if now.UnixMilli()-v.LastSeen >= heartbeat.Milliseconds() {
			delete(s.activity, id)
		}
	}
	for k, r := range s.requests {
		if !now.Before(r.expiry) {
			delete(s.requests, k)
		}
	}
}

// The random key stays on the client after redemption. Neither the database
// nor a device list contains a reusable credential or an unwrapped password.
func deviceAEAD(key string) (cipher.AEAD, error) {
	keyBytes, e := hex.DecodeString(key)
	if e != nil || len(keyBytes) != 32 {
		return nil, unauth
	}
	block, e := aes.NewCipher(keyBytes)
	if e != nil {
		return nil, e
	}
	return cipher.NewGCMWithRandomNonce(block)
}
func (s *deviceStore) resolve(r *http.Request) (bool, error) {
	u, p, ok := r.BasicAuth()
	if !ok || !strings.HasPrefix(p, devicePrefix) {
		return false, nil
	}
	id, key, ok := strings.Cut(strings.TrimPrefix(p, devicePrefix), ".")
	if !ok || !lanHex.MatchString(id) || !lanHex.MatchString(key) || !loginRE.MatchString(u) || len(r.Header.Values("Authorization")) != 1 {
		return false, unauth
	}
	s.Lock()
	defer s.Unlock()
	if e := s.open(); e != nil {
		return false, e
	}
	var ciphertext []byte
	if e := s.db.QueryRow("SELECT sealed FROM devices WHERE id=? AND login=?", id, u).Scan(&ciphertext); e != nil {
		if errors.Is(e, sql.ErrNoRows) {
			return false, unauth
		}
		return false, e
	}
	aead, e := deviceAEAD(key)
	if e != nil {
		return false, e
	}
	plain, e := aead.Open(nil, nil, ciphertext, []byte(u+"."+id))
	if e != nil {
		return false, unauth
	}
	if r.URL.Path == apiPrefix+"events" || r.URL.Path == apiPrefix+"profile" {
		s.touchDevice(id, r.Header.Get("X-Space-Version"))
		*r = *r.WithContext(context.WithValue(r.Context(), deviceContextKey{}, deviceReference(u, id)))
	}
	r.SetBasicAuth(u, string(plain))
	return true, nil
}
func (s *deviceStore) run(op string, d map[string]any, c credentials) (any, error) {
	s.Lock()
	defer s.Unlock()
	now := time.Now()
	id := field(d, "id")
	if op == "device-start" {
		if len(s.requests) >= 1024 {
			return nil, slow
		}
		n, e := rand.Int(rand.Reader, big.NewInt(1000000))
		if e != nil {
			return nil, e
		}
		id = token()
		q := deviceRequest{code: fmt.Sprintf("%06d", n), proof: token(), expiry: now.Add(5 * time.Minute)}
		s.requests[id] = q
		return map[string]string{"id": id, "code": q.code, "proof": q.proof}, nil
	}
	if op == "device-poll" || op == "device-approve" {
		q, ok := s.requests[id]
		if !ok || !now.Before(q.expiry) {
			return nil, problem{410, "Подключение истекло. Начните заново на ПК."}
		}
		if op == "device-poll" {
			if field(d, "proof") != q.proof {
				return nil, denied
			}
			if q.secret == "" {
				return map[string]bool{"waiting": true}, nil
			}
			delete(s.requests, id)
			return map[string]string{"username": q.login, "credential": q.secret}, nil
		}
		if q.secret != "" {
			return nil, denied
		}
		if field(d, "code") != q.code {
			q.attempts++
			if q.attempts >= 5 {
				delete(s.requests, id)
			} else {
				s.requests[id] = q
			}
			return nil, problem{400, "Проверьте шесть цифр в окне Space на вашем ПК."}
		}
	}
	if e := s.open(); e != nil {
		return nil, e
	}
	switch op {
	case "device-approve":
		q := s.requests[id]
		key := token()
		g, e := deviceAEAD(key)
		if e != nil {
			return nil, e
		}
		encrypted := g.Seal(nil, nil, []byte(c.p), []byte(c.u+"."+id))
		result, e := s.db.Exec("INSERT INTO devices SELECT ?,?,?,? WHERE (SELECT COUNT(*) FROM devices WHERE login=?)<50", id, c.u, now.UnixMilli(), encrypted, c.u)
		if e != nil {
			return nil, e
		}
		if n, _ := result.RowsAffected(); n != 1 {
			return nil, problem{409, "Отключите старые устройства."}
		}
		q.login = c.u
		q.secret = devicePrefix + id + "." + key
		s.requests[id] = q
	case "devices":
		rows, e := s.db.Query("SELECT id,created FROM devices WHERE login=? ORDER BY created DESC", c.u)
		if e != nil {
			return nil, e
		}
		defer rows.Close()
		result := []any{}
		for rows.Next() {
			var name string
			var created int64
			if e = rows.Scan(&name, &created); e != nil {
				return nil, e
			}
			result = append(result, map[string]any{"id": name, "created": created})
		}
		return map[string]any{"username": c.u, "displayName": displayName(c.u), "items": result}, rows.Err()
	case "device-revoke":
		if _, e := s.db.Exec("DELETE FROM devices WHERE id=? AND login=?", id, c.u); e != nil {
			return nil, e
		}
		installations.forget(c.u, id)
		if s.requests[id].login == c.u {
			delete(s.requests, id)
		}
	default:
		return nil, bad
	}
	return map[string]bool{"ok": true}, nil
}
func (s *deviceStore) api(w http.ResponseWriter, r *http.Request, op string, d map[string]any) error {
	if (op == "devices" && r.Method != "GET") || (op != "devices" && r.Method != "POST") {
		return bad
	}
	if limited("pair:"+clientIP(r), 3600) {
		return slow
	}
	var c credentials
	if op == "device-start" {
		if limited("device-start:"+clientIP(r), 120) {
			return slow
		}
	} else if op != "device-poll" {
		authMu.Lock()
		c = sessions[sid(r)]
		authMu.Unlock()
		if c.u == "" || time.Now().After(c.until) {
			return unauth
		}
		if e := authenticate(r, c); e != nil {
			return e
		}
	}
	v, e := s.run(op, d, c)
	if e == nil {
		respond(w, 200, v)
	}
	return e
}
