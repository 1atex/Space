package transfer

import (
	"encoding/json"
	"errors"
	"fmt"
	"net/http"
	"os"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"sync"
	"time"
)

const maxFile = 1 << 40
const maxChunk = 8 << 20
const reserve = 4 << 30

var sessionID = regexp.MustCompile("^[0-9a-f]{48}$")

// Authorizer adds the portal's application policy to the mandatory DAV checks.
// Install it before serving requests. 200 grants access, 4xx/5xx rejects it.
type Authorizer interface {
	SetPolicy(check func(user, path string, growth int64, write bool) int)
}

func (g *gateway) SetPolicy(check func(string, string, int64, bool) int) { g.policy = check }
func (g *gateway) allowed(user, p string, growth int64, write bool) int {
	if g.policy == nil {
		return 200
	}
	n := g.policy(user, p, growth, write)
	if n == 200 || n >= 400 && n <= 599 {
		return n
	}
	return 403
}

// New opens an exclusive local spool for one portal instance. Refuse to start
// with missing acknowledged bytes instead of silently resuming at offset zero.
func New(origin, spool string, changed func()) http.Handler {
	g := newGateway(origin)
	if spool == "" {
		panic("spool directory required")
	}
	s, err := openStore(filepath.Join(spool, "sessions-v2"))
	if err != nil {
		panic(fmt.Errorf("space transfer spool: %w", err))
	}
	g.store = s
	g.changed = changed
	return g
}

// No Basic credentials or password-derived tokens belong in a receipt.
type receipt struct {
	ETag                        string `json:",omitempty"`
	Base                        string `json:",omitempty"`
	OriginalPath                string `json:",omitempty"`
	KeepBoth                    bool   `json:",omitempty"`
	ID, User, Path              string
	Total, Offset, OldSize      int64
	Overwrite, Publishing, Done bool
	Temp                        string
	Updated                     int64
}

type job struct {
	mu            sync.Mutex
	state         receipt
	busy, removed bool
	failure       int
}

type usage struct {
	bytes  int64
	active int
}
type store struct {
	dir            string
	limit, perUser int64
	// A job lock may precede the store lock, never the other way round.
	mu                      sync.Mutex
	jobs                    map[string]*job
	users                   map[string]usage
	pending                 map[string]int64
	total, inFlight         int64
	active                  int
	queue, workers, writers chan struct{}
}

func limitFromEnv(key string, fallback int64) int64 {
	if v := os.Getenv(key); v != "" {
		n, e := strconv.ParseInt(v, 10, 64)
		if e != nil || n <= 0 || n > 1<<55 {
			panic("invalid " + key)
		}
		return n
	}
	return fallback
}

func openStore(dir string) (*store, error) {
	if dir == "" {
		return nil, errors.New("spool directory required")
	}
	if err := os.MkdirAll(dir, 0700); err != nil {
		return nil, err
	}
	info, err := os.Lstat(dir)
	if err != nil || !info.IsDir() {
		return nil, errors.New("invalid spool directory")
	}
	if info.Mode().Perm()&0077 != 0 {
		if err := os.Chmod(dir, 0700); err != nil {
			return nil, err
		}
	}
	files, err := os.ReadDir(dir)
	if err != nil {
		return nil, err
	}
	s := &store{dir: dir, limit: limitFromEnv("SPACE_SPOOL_MAX_BYTES", 128<<30), perUser: limitFromEnv("SPACE_SPOOL_USER_BYTES", 96<<30),
		pending: make(map[string]int64), users: make(map[string]usage), jobs: make(map[string]*job), queue: make(chan struct{}, 256),
		workers: make(chan struct{}, 6), writers: make(chan struct{}, 64)}
	for _, f := range files {
		id, ok := strings.CutSuffix(f.Name(), ".json")
		if !ok || !sessionID.MatchString(id) {
			continue
		}
		if !f.Type().IsRegular() {
			return nil, errors.New("invalid receipt type")
		}
		b, err := os.ReadFile(s.file(id, ".json"))
		if err != nil {
			return nil, err
		}
		var v receipt
		if json.Unmarshal(b, &v) != nil || v.ID != id || !validPath(v.Path) || v.User == "" || !validBinding(v) ||
			v.Total < -1 || v.Total > maxFile || v.Offset < 0 || v.Offset > maxFile ||
			v.Total >= 0 && v.Offset > v.Total || (v.Done && v.Total >= 0 && v.Offset != v.Total) || !sessionID.MatchString(v.Temp) {
			return nil, errors.New("invalid upload receipt")
		}
		if v.Done {
			_ = os.Remove(s.file(id, ".part"))
			_ = os.Remove(s.file(id, ".blocks"))
			if time.Since(time.Unix(v.Updated, 0)) > 30*24*time.Hour {
				if err := os.Remove(s.file(id, ".json")); err != nil {
					return nil, err
				}
				continue
			}
		} else {
			stat, e := os.Lstat(s.file(id, ".part"))
			if e != nil || !stat.Mode().IsRegular() || stat.Size() < v.Offset {
				return nil, errors.New("incomplete spool data")
			}
			// A crash between data.Sync and receipt.Rename can leave uncommitted bytes.
			if stat.Size() > v.Offset {
				if err := os.Truncate(s.file(id, ".part"), v.Offset); err != nil {
					return nil, err
				}
			}
			s.adjust(v.User, v.Offset, 1)
			s.pending[v.folder()] += v.growth(0)
		}
		s.jobs[id] = &job{state: v}
	}
	// Remove only orphaned files in this gateway's generated namespace.
	for _, f := range files {
		id, ok := strings.CutSuffix(f.Name(), ".part")
		if !ok {
			id, ok = strings.CutSuffix(f.Name(), ".blocks")
		}
		if (ok && sessionID.MatchString(id) && s.jobs[id] == nil) || strings.HasPrefix(f.Name(), ".receipt-") {
			if f.Type().IsRegular() {
				_ = os.Remove(filepath.Join(dir, f.Name()))
			}
		}
	}
	return s, nil
}

func (s *store) file(id, suffix string) string { return filepath.Join(s.dir, id+suffix) }
func (s *store) persist(v receipt) error {
	b, err := json.Marshal(v)
	if err != nil {
		return err
	}
	f, err := os.CreateTemp(s.dir, ".receipt-")
	if err != nil {
		return err
	}
	defer os.Remove(f.Name())
	if _, err = f.Write(b); err == nil {
		err = f.Sync()
	}
	if e := f.Close(); err == nil {
		err = e
	}
	if err != nil {
		return err
	}
	if err := os.Rename(f.Name(), s.file(v.ID, ".json")); err != nil {
		return err
	}
	return syncDirectory(s.dir)
}

func (s *store) adjust(user string, delta int64, count int) {
	value := s.users[user]
	value.bytes += delta
	value.active += count
	if value.active == 0 {
		delete(s.users, user)
	} else {
		s.users[user] = value
	}
	s.total += delta
	s.active += count
}

func (s *store) lookup(id string) *job {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.jobs[id]
}
func (s *store) create(v receipt) (*job, int) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if j := s.jobs[v.ID]; j != nil {
		return j, 200
	}
	if s.active >= 4096 || s.users[v.User].active >= 64 {
		return nil, 429
	}
	if v.Total > s.perUser || v.Total > s.limit || available(s.dir) < reserve {
		return nil, 507
	}
	f, err := os.OpenFile(s.file(v.ID, ".part"), os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
	if err != nil {
		return nil, 507
	}
	if err = f.Sync(); err == nil {
		err = f.Close()
	} else {
		f.Close()
	}
	if err != nil || s.persist(v) != nil {
		if _, e := os.Stat(s.file(v.ID, ".json")); os.IsNotExist(e) {
			_ = os.Remove(s.file(v.ID, ".part"))
		}
		return nil, 507
	}
	j := &job{state: v}
	s.jobs[v.ID] = j
	s.adjust(v.User, 0, 1)
	return j, 200
}

func (v receipt) folder() string {
	folder, _, _ := strings.Cut(strings.TrimPrefix(v.Path, "/"), "/")
	return folder
}
func (v receipt) growth(extra int64) int64 { return max(0, v.Offset+extra-v.OldSize) }

// Reserve both the spool and the growth against the shared folder while
// chunks are in flight. Submit the combined amount to the portal outside mu.
func (s *store) claim(v receipt, n int64) (int64, bool) {
	user := v.User
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.users[user].bytes+n > s.perUser || s.total+n > s.limit ||
		available(s.dir) < reserve+s.total+s.inFlight+2*n {
		return 0, false
	}
	s.adjust(user, n, 0)
	s.inFlight += n
	s.pending[v.folder()] += v.growth(n) - v.growth(0)
	return s.pending[v.folder()], true
}
func (s *store) settle(v receipt, n int64, ok bool) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.inFlight -= n
	if !ok {
		s.adjust(v.User, -n, 0)
		s.pending[v.folder()] -= v.growth(n) - v.growth(0)
	}
}

func (s *store) retire(j *job, cancel bool) int {
	s.mu.Lock()
	defer s.mu.Unlock()
	v := j.state
	if cancel {
		if os.Remove(s.file(v.ID, ".json")) != nil || syncDirectory(s.dir) != nil {
			return 500
		}
		j.removed = true
		delete(s.jobs, v.ID)
	}
	_ = os.Remove(s.file(v.ID, ".part"))
	_ = os.Remove(s.file(v.ID, ".blocks"))
	s.adjust(v.User, -v.Offset, -1)
	s.pending[v.folder()] -= v.growth(0)
	return 204
}
