package main

import (
	"context"
	"maps"
	"net/http"
	"path"
	"strings"
	"sync"
	"time"
	"unicode"
	"unicode/utf8"
)

// Breadth-first DAV walk, always as the requester. Cursors contain pending
// directory names and a position, never passwords, file lists or contents.
const (
	searchPage       = 64
	searchDirs       = 96
	searchEntries    = 6000
	searchQueueBytes = 256 << 10
	searchQueueCount = 4096
)

type searchHit struct {
	fileItem
	Path string `json:"path"`
}
type searchReply struct {
	Items   []searchHit `json:"items"`
	Cursor  string      `json:"cursor"`
	Partial bool        `json:"partial"`
}

type searchWalk struct {
	user, query string
	generation  uint64
	queue       []string
	bytes, skip int
	expires     time.Time
}
type searchBook struct {
	sync.Mutex
	pending map[string]*searchWalk
	active  map[string]bool
}

var fileSearch = searchBook{pending: map[string]*searchWalk{}, active: map[string]bool{}}
var searchRestart = problem{410, "Поиск устарел. Запустите его ещё раз."}

func searchGeneration() uint64 {
	rightsMu.Lock()
	defer rightsMu.Unlock()
	return generation
}

func (b *searchBook) start(user, q, id string, gen uint64) (*searchWalk, error) {
	b.Lock()
	defer b.Unlock()
	now := time.Now()
	for k, v := range b.pending {
		if !v.expires.After(now) || v.generation != gen {
			delete(b.pending, k)
		}
	}
	if len(b.active) >= 4 || b.active[user] {
		return nil, slow
	}
	var state *searchWalk
	if id != "" {
		state = b.pending[id]
		if state == nil || state.user != user || state.query != q || state.generation != gen {
			return nil, searchRestart
		}
		delete(b.pending, id)
	} else {
		state = &searchWalk{user: user, query: q, generation: gen, queue: []string{"/"}, bytes: 1}
	}
	b.active[user] = true
	return state, nil
}
func (b *searchBook) release(user string) {
	b.Lock()
	defer b.Unlock()
	delete(b.active, user)
}
func (b *searchBook) save(state *searchWalk) string {
	b.Lock()
	defer b.Unlock()
	// Keep at most two unfinished queries per user and 64 across the portal.
	count := 0
	var oldest, own string
	for id, v := range b.pending {
		if oldest == "" || v.expires.Before(b.pending[oldest].expires) {
			oldest = id
		}
		if v.user == state.user {
			count++
			if own == "" || v.expires.Before(b.pending[own].expires) {
				own = id
			}
		}
	}
	if count >= 2 {
		delete(b.pending, own)
	} else if len(b.pending) >= 64 {
		delete(b.pending, oldest)
	}
	state.expires = time.Now().Add(2 * time.Minute)
	id := token()
	b.pending[id] = state
	return id
}

func (s *searchWalk) page(r *http.Request, c credentials, roots scopeSet) (searchReply, error) {
	out := searchReply{Items: []searchHit{}}
	until := time.Now().Add(750 * time.Millisecond)
	remaining := searchEntries
	for n := 0; n < searchDirs && len(s.queue) > 0 && time.Now().Before(until); n++ {
		dir := s.queue[0]
		if e := r.Context().Err(); e != nil {
			return out, e
		}
		if dir != "/" && !roots[liveRoot(dir)] {
			return out, denied
		}
		list, e := findFiles(r, c, dir, false)
		if e != nil {
			p, ok := e.(problem)
			if dir == "/" || !ok || p.code != 403 && p.code != 404 {
				return out, e
			}
			out.Partial = true
		}
		for i := s.skip; i < len(list); i++ {
			if len(out.Items) >= searchPage || remaining == 0 {
				s.skip = i
				return out, nil
			}
			remaining--
			f := list[i]
			if dir == "/" && (!f.Dir || !roots[f.Name]) {
				continue
			}
			full := path.Join(dir, f.Name)
			if liveHidden(full) {
				continue
			}
			if f.Dir {
				if s.bytes+len(full) > searchQueueBytes || len(s.queue) >= searchQueueCount {
					out.Partial = true
				} else {
					s.queue = append(s.queue, full)
					s.bytes += len(full)
				}
			}
			if strings.Contains(strings.ToLower(f.Name), s.query) {
				out.Items = append(out.Items, searchHit{f, full})
			}
		}
		s.queue[0] = ""
		s.queue = s.queue[1:]
		s.bytes -= len(dir)
		s.skip = 0
		if len(out.Items) >= searchPage || remaining == 0 {
			break
		}
	}
	return out, nil
}

// handleAPI has checked both session and Basic/device credentials.
func searchAPI(w http.ResponseWriter, r *http.Request, c credentials) error {
	if r.Method != "GET" || !loginRE.MatchString(c.u) {
		return denied
	}
	if limited("search:"+c.u, 120) {
		return slow
	}
	args := r.URL.Query()
	q := strings.TrimSpace(args.Get("q"))
	if !utf8.ValidString(q) || len(q) > 480 || utf8.RuneCountInString(q) < 2 || utf8.RuneCountInString(q) > 120 ||
		strings.ContainsAny(q, "/\\") || strings.IndexFunc(q, unicode.IsControl) >= 0 {
		return bad
	}
	state, e := fileSearch.start(c.u, strings.ToLower(q), args.Get("cursor"), searchGeneration())
	if e != nil {
		return e
	}
	defer fileSearch.release(c.u)
	roots, e := liveScopes(c.u)
	if e != nil {
		return e
	}
	ctx, cancel := context.WithTimeout(r.Context(), 4*time.Second)
	defer cancel()
	result, e := state.page(r.WithContext(ctx), c, roots)
	if e != nil {
		return e
	}
	latest, e := liveScopes(c.u)
	if e != nil {
		return e
	}
	if searchGeneration() != state.generation || !maps.Equal(roots, latest) {
		return searchRestart
	}
	if len(state.queue) > 0 {
		result.Cursor = fileSearch.save(state)
	}
	w.Header().Set("Cache-Control", "private, no-store")
	respond(w, 200, result)
	return nil
}
