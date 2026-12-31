package main

import (
	"crypto/sha256"
	"encoding/hex"
	"net/http"
	"path"
	"sort"
	"strings"
	"sync"
	"time"
)

const (
	liveHistory = 256
	livePage    = 40
)

// This feed is transient. Only authenticated clients sharing a mount see
// each other's presence. File paths and moves are filtered again at delivery.
type liveItem struct {
	Dir                    bool
	User, Path, To, Action string
	Seq, At, Done, Total   int64
}
type liveReply struct {
	Cursor, Policy string
	Items          []liveItem
	Active         []liveItem
	Editing        []liveItem
	Online         []string
}
type scopeSet map[string]bool
type liveWatch struct {
	roots scopeSet
	eco   bool
}
type liveVersion struct {
	full, eco string
}
type presence struct {
	seen  time.Time
	roots scopeSet
}
type liveBus struct {
	sync.Mutex
	seq      int64
	policy   string
	versions map[string]liveVersion
	waiting  map[chan struct{}]liveWatch
	seen     map[string]presence
	items    [liveHistory]liveItem
	uploads  map[string]liveItem
	editors  map[editKey]editSession
}

func newLive() *liveBus {
	return &liveBus{policy: token(), versions: map[string]liveVersion{}, waiting: map[chan struct{}]liveWatch{}, seen: map[string]presence{}, uploads: map[string]liveItem{}}
}

var live = newLive()

func liveDigest(data []byte) string { h := sha256.Sum256(data); return hex.EncodeToString(h[:]) }
func liveRoot(p string) string      { top, _, _ := strings.Cut(strings.TrimPrefix(p, "/"), "/"); return top }
func liveScopes(user string) (scopeSet, error) {
	cfg, e := memberReadConfig()
	if e != nil {
		return nil, e
	}
	grants := cfg.users[user]
	if len(grants) == 0 {
		return nil, denied
	}
	roots := scopeSet{}
	for _, f := range cfg.Spaces {
		if grants[f.ID] != "" {
			roots[f.Name] = true
		}
	}
	return roots, nil
}
func overlap(a, b scopeSet) bool {
	if len(a) > len(b) {
		a, b = b, a
	}
	for x := range a {
		if b[x] {
			return true
		}
	}
	return false
}
func (b *liveBus) wake(roots scopeSet) {
	b.notify(roots, false)
}
func (b *liveBus) notify(roots scopeSet, progressOnly bool) {
	for x := range roots {
		v := b.versions[x]
		v.full = token()
		if !progressOnly {
			v.eco = v.full
		}
		b.versions[x] = v
	}
	for ch, watch := range b.waiting {
		if progressOnly && watch.eco {
			continue
		}
		if roots == nil || overlap(roots, watch.roots) {
			close(ch)
			delete(b.waiting, ch)
		}
	}
}
func (b *liveBus) policyChanged() {
	b.Lock()
	defer b.Unlock()
	b.policy = token()
	b.seen = map[string]presence{}
	b.editors = nil
	b.versions = map[string]liveVersion{}
	b.wake(nil)
}
func liveHidden(p string) bool {
	return strings.HasPrefix(path.Base(p), ".space-") && strings.HasSuffix(p, ".part")
}
func (b *liveBus) push(user, action, src, dst string, size int64, directory ...bool) {
	if !validPath(src, true) || liveHidden(src) || dst != "" && (!validPath(dst, true) || liveHidden(dst)) {
		return
	}
	b.Lock()
	defer b.Unlock()
	b.seq++
	b.items[b.seq%liveHistory] = liveItem{User: user, Action: action, Path: src, To: dst, At: time.Now().UnixMilli(), Seq: b.seq, Total: size, Dir: len(directory) > 0 && directory[0]}
	scopes := scopeSet{liveRoot(src): true}
	if dst != "" {
		scopes[liveRoot(dst)] = true
	}
	b.wake(scopes)
}
func (b *liveBus) uploading(key, user, p string, done, total int64) {
	if !validPath(p, true) || liveHidden(p) {
		return
	}
	b.Lock()
	defer b.Unlock()
	was, ok := b.uploads[key]
	now := time.Now().UnixMilli()
	if done < 0 {
		if !ok {
			return
		}
		delete(b.uploads, key)
	} else {
		if ok && now-was.At < 1200 {
			return
		}
		if !ok && len(b.uploads) >= 256 {
			return
		}
		b.uploads[key] = liveItem{User: user, Action: "upload", Path: p, Done: done, Total: total, At: now}
	}
	b.notify(scopeSet{liveRoot(p): true}, true)
}
func (b *liveBus) expire(now time.Time) {
	b.Lock()
	defer b.Unlock()
	b.expireEditors(now)
	for k, v := range b.seen {
		if now.Sub(v.seen) > 85*time.Second {
			delete(b.seen, k)
			b.wake(v.roots)
		}
	}
	for k, v := range b.uploads {
		if now.UnixMilli()-v.At > 45000 {
			delete(b.uploads, k)
			b.notify(scopeSet{liveRoot(v.Path): true}, true)
		}
	}
}
func (b *liveBus) touch(user string, roots scopeSet) {
	old, ok := b.seen[user]
	if !ok && len(b.seen) >= 4096 {
		return
	}
	b.seen[user] = presence{time.Now(), roots}
	if !ok || time.Since(old.seen) > 85*time.Second {
		b.wake(roots)
	}
}
func (b *liveBus) hasUploads(roots scopeSet) bool {
	for _, v := range b.uploads {
		if roots[liveRoot(v.Path)] {
			return true
		}
	}
	return false
}
func (b *liveBus) cursor(watch liveWatch) string {
	keys := make([]string, 0, len(watch.roots))
	for k := range watch.roots {
		keys = append(keys, k)
	}
	sort.Strings(keys)
	data := make([]byte, 0, 1+len(b.policy)*(1+len(keys)))
	data = append(data, b.policy...)
	// Both views share a cursor when there is no progress to display.
	progress := !watch.eco && b.hasUploads(watch.roots)
	if progress {
		data = append(data, 'P')
	}
	for _, k := range keys {
		v := b.versions[k]
		if progress {
			data = append(data, v.full...)
		} else {
			data = append(data, v.eco...)
		}
	}
	return liveDigest(data)
}
func (b *liveBus) snapshot(watch liveWatch) liveReply {
	roots := watch.roots
	out := liveReply{Cursor: b.cursor(watch), Policy: b.policy, Items: make([]liveItem, 0, min(b.seq, livePage)), Online: []string{}, Active: []liveItem{}}
	for user, p := range b.seen {
		if time.Since(p.seen) < 85*time.Second && overlap(p.roots, roots) {
			out.Online = append(out.Online, user)
		}
	}
	sort.Strings(out.Online)
	out.Editing = b.visibleEditors(roots, time.Now())
	for seq := b.seq; seq > 0 && b.seq-seq < liveHistory && len(out.Items) < livePage; seq-- {
		v := b.items[seq%liveHistory]
		if !roots[liveRoot(v.Path)] || v.To != "" && !roots[liveRoot(v.To)] {
			continue
		}
		out.Items = append(out.Items, v)
	}
	if watch.eco {
		return out
	}
	for _, v := range b.uploads {
		if roots[liveRoot(v.Path)] && time.Now().UnixMilli()-v.At < 45000 && len(out.Active) < 24 {
			out.Active = append(out.Active, v)
		}
	}
	sort.Slice(out.Active, func(i, j int) bool { return out.Active[i].At > out.Active[j].At })
	return out
}
func (b *liveBus) compactReply(r *http.Request, watch liveWatch) bool {
	return r.Header.Get("X-Space-Compact") == "1" && r.URL.Query().Get("since") == b.cursor(watch)
}

func (b *liveBus) serve(w http.ResponseWriter, r *http.Request, c credentials) error {
	for i := 0; i < 2; i++ {
		if i != 0 && r.Header.Get("X-Space-Compact") == "1" {
			// A presence or active upload may have expired during the long poll
			// even without a new file event. Advance its cursor before comparing.
			b.expire(time.Now())
		}
		b.Lock()
		policy := b.policy
		b.Unlock()
		roots, e := liveScopes(c.u)
		if e != nil {
			return e
		}
		b.Lock()
		if policy != b.policy {
			b.Unlock()
			return slow
		}
		b.touch(c.u, roots)
		watch := liveWatch{roots: roots, eco: r.Header.Get("X-Space-Eco") == "1"}
		if i != 0 && b.compactReply(r, watch) {
			b.Unlock()
			w.WriteHeader(http.StatusNoContent)
			return nil
		}
		if i != 0 || b.cursor(watch) != r.URL.Query().Get("since") {
			reply := b.snapshot(watch)
			b.Unlock()
			respond(w, 200, reply)
			return nil
		}
		ch := make(chan struct{})
		b.waiting[ch] = watch
		b.Unlock()
		select {
		case <-r.Context().Done():
		case <-ch:
			// Collapse a burst of file copies into a single Explorer refresh.
			select {
			case <-r.Context().Done():
			case <-time.After(230 * time.Millisecond):
			}
		case <-time.After(29 * time.Second):
		}
		b.Lock()
		delete(b.waiting, ch)
		b.Unlock()
		if r.Context().Err() != nil {
			return nil
		}
	}
	return nil
}
