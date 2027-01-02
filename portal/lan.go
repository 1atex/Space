package main

import (
	"context"
	"crypto/rand"
	"crypto/sha256"
	"encoding/base64"
	"fmt"
	"io"
	"math/big"
	"net/http"
	"net/netip"
	"path"
	"regexp"
	"strconv"
	"strings"
	"sync"
	"time"
)

// LAN rendezvous is intentionally ephemeral. The portal neither connects to
// private addresses nor stores passwords. Losing this state falls back to DAV.
type lanPair struct {
	host, guest, addr, fingerprint string
	until                          time.Time
	auto                           *autoRoute
}
type lanGrant struct {
	pair      lanPair
	path, tag string
	size      int64
	until     time.Time
}
type lanRegistry struct {
	mu           sync.Mutex
	codes, pairs map[string]lanPair
	grants       map[string]lanGrant
	checks       chan struct{}
	digests      map[lanRange]lanHashes
	auto         autoRegistry
}

func newLAN() *lanRegistry {
	return &lanRegistry{codes: make(map[string]lanPair), pairs: make(map[string]lanPair), grants: make(map[string]lanGrant),
		checks: make(chan struct{}, 4), digests: make(map[lanRange]lanHashes),
		auto: autoRegistry{path: "secrets/autoswarm.json", devices: make(map[string]*autoDevice)}}
}

var lan = newLAN()
var lanHex = regexp.MustCompile("^[a-f0-9]{64}$")
var lanCode = regexp.MustCompile("^[0-9]{10}$")

func (l *lanRegistry) expire(now time.Time) {
	l.mu.Lock()
	defer l.mu.Unlock()
	l.expireAuto(now)
	for k, v := range l.codes {
		if !now.Before(v.until) {
			delete(l.codes, k)
		}
	}
	for k, v := range l.pairs {
		if !now.Before(v.until) {
			delete(l.pairs, k)
		}
	}
	for k, v := range l.grants {
		if !now.Before(v.until) {
			delete(l.grants, k)
		}
	}
	for k, v := range l.digests {
		if !now.Before(v.until) {
			delete(l.digests, k)
		}
	}
}

func (l *lanRegistry) open(c credentials, addr, fp string) (any, error) {
	ap, err := netip.ParseAddrPort(addr)
	if err != nil || !ap.Addr().Is4() || !ap.Addr().IsPrivate() || ap.Port() < 1024 || !lanHex.MatchString(fp) {
		return nil, bad
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	if len(l.codes) >= 1024 {
		return nil, slow
	}
	for {
		n, e := rand.Int(rand.Reader, big.NewInt(10000000000))
		if e != nil {
			return nil, e
		}
		code := fmt.Sprintf("%010d", n)
		if _, used := l.codes[code]; used {
			continue
		}
		l.codes[code] = lanPair{host: c.u, addr: ap.String(), fingerprint: fp, until: time.Now().Add(10 * time.Minute)}
		return map[string]string{"code": code}, nil
	}
}
func (l *lanRegistry) join(c credentials, code string) (any, error) {
	l.mu.Lock()
	defer l.mu.Unlock()
	v, ok := l.codes[code]
	if !lanCode.MatchString(code) || !ok || !time.Now().Before(v.until) {
		return nil, denied
	}
	if len(l.pairs) >= 4096 {
		return nil, slow
	}
	delete(l.codes, code)
	id := token()
	v.guest = c.u
	v.until = time.Now().Add(8 * time.Hour)
	l.pairs[id] = v
	return map[string]string{"address": v.addr, "fingerprint": v.fingerprint, "pair": id}, nil
}

// A pair is never an access grant. Check the same path under both policies
// and check DAV under the calling user's credentials on each side.
func (l *lanRegistry) version(r *http.Request, c credentials, v lanPair, p string) (string, int64, error) {
	if !validPath(p, true) || strings.HasPrefix(path.Base(p), ".space-") || !l.allowed(r, v, p) {
		return "", 0, denied
	}
	tag, n, err := quickHead(r, c, p)
	if err != nil || !strongTag(tag) || n < 0 {
		return "", 0, denied
	}
	return tag, n, nil
}
func (l *lanRegistry) issue(r *http.Request, c credentials, id, p string) (any, error) {
	l.mu.Lock()
	v, ok := l.pairs[id]
	l.mu.Unlock()
	if !ok || v.guest != c.u || !time.Now().Before(v.until) {
		return nil, denied
	}
	tag, n, e := l.version(r, c, v, p)
	if e != nil {
		return nil, e
	}
	ticket := token()
	l.mu.Lock()
	defer l.mu.Unlock()
	if len(l.grants) >= 4096 {
		return nil, slow
	}
	if !time.Now().Before(v.until) {
		return nil, denied
	}
	l.grants[ticket] = lanGrant{pair: v, path: p, tag: tag, size: n, until: time.Now().Add(45 * time.Second)}
	return map[string]any{"ticket": ticket, "size": n, "etag": tag}, nil
}
func (l *lanRegistry) redeem(r *http.Request, c credentials, ticket, fp string) (any, error) {
	l.mu.Lock()
	g, ok := l.grants[ticket]
	allowed := ok && g.pair.host == c.u && g.pair.fingerprint == fp
	if allowed {
		delete(l.grants, ticket)
	}
	l.mu.Unlock()
	if !allowed || !time.Now().Before(g.until) || !time.Now().Before(g.pair.until) {
		return nil, denied
	}
	tag, n, e := l.version(r, c, g.pair, g.path)
	if e != nil || tag != g.tag || n != g.size || !time.Now().Before(g.until) || !time.Now().Before(g.pair.until) || (g.pair.auto != nil && !l.allowed(r, g.pair, g.path)) {
		return nil, denied
	}
	return map[string]any{"path": g.path, "size": n, "etag": tag}, nil
}

type lanRange struct {
	user, path, tag            string
	size, offset, block, count int64
}

type lanHashes struct {
	values []string
	until  time.Time
}

// The recipient checks peer bytes against the portal's independent DAV read.
// Only hashes stay in memory, keyed by account, version and exact byte range.
func (l *lanRegistry) hashes(r *http.Request, c credentials, key lanRange) ([]string, error) {
	l.mu.Lock()
	cached, ok := l.digests[key]
	l.mu.Unlock()
	if ok && time.Now().Before(cached.until) {
		return cached.values, nil
	}
	select {
	case l.checks <- struct{}{}:
		defer func() { <-l.checks }()
	default:
		return nil, slow
	}
	n := min(key.block*key.count, key.size-key.offset)
	end := key.offset + n - 1
	req, err := http.NewRequestWithContext(r.Context(), http.MethodGet, davURL(key.path), nil)
	if err != nil {
		return nil, err
	}
	req.SetBasicAuth(c.u, c.p)
	req.Header.Set("X-Real-IP", clientIP(r))
	req.Header.Set("Accept-Encoding", "identity")
	req.Header.Set("If-Match", key.tag)
	req.Header.Set("Range", fmt.Sprintf("bytes=%d-%d", key.offset, end))
	res, err := httpClient.Do(req)
	if err != nil {
		return nil, err
	}
	defer res.Body.Close()
	partial := res.StatusCode == 206 && res.Header.Get("Content-Range") == fmt.Sprintf("bytes %d-%d/%d", key.offset, end, key.size)
	whole := res.StatusCode == 200 && key.offset == 0 && n == key.size
	if (!partial && !whole) || res.ContentLength != n || res.Header.Get("ETag") != key.tag {
		return nil, denied
	}
	values := make([]string, 0, key.count)
	h := sha256.New()
	buf := make([]byte, 64<<10)
	for n > 0 {
		length := min(n, key.block)
		h.Reset()
		got, err := io.CopyBuffer(h, io.LimitReader(res.Body, length), buf)
		if err != nil || got != length {
			return nil, denied
		}
		values = append(values, base64.StdEncoding.EncodeToString(h.Sum(nil)))
		n -= length
	}
	l.mu.Lock()
	if len(l.digests) >= 128 {
		for k := range l.digests {
			delete(l.digests, k)
			break
		}
	}
	l.digests[key] = lanHashes{values, time.Now().Add(60 * time.Second)}
	l.mu.Unlock()
	return values, nil
}

func (l *lanRegistry) blocks(r *http.Request, c credentials, d map[string]any) (any, error) {
	id, p := field(d, "pair"), field(d, "path")
	l.mu.Lock()
	v, ok := l.pairs[id]
	l.mu.Unlock()
	if !ok || v.guest != c.u || !time.Now().Before(v.until) {
		return nil, denied
	}
	offset, e1 := strconv.ParseInt(field(d, "offset"), 10, 64)
	block, e2 := strconv.ParseInt(field(d, "block"), 10, 64)
	count, e3 := strconv.ParseInt(field(d, "count"), 10, 64)
	if e1 != nil || e2 != nil || e3 != nil || offset < 0 || block < 1 || block > 2<<20 || count < 1 || count > 8 {
		return nil, bad
	}
	ctx, cancel := context.WithTimeout(r.Context(), 8*time.Second)
	defer cancel()
	r = r.WithContext(ctx)
	tag, size, e := l.version(r, c, v, p)
	if e != nil || tag != field(d, "etag") || offset >= size || (count-1)*block >= size-offset {
		return nil, denied
	}
	values, e := l.hashes(r, c, lanRange{c.u, p, tag, size, offset, block, count})
	if e != nil {
		return nil, e
	}
	if !time.Now().Before(v.until) || !l.allowed(r, v, p) {
		return nil, denied
	}
	return map[string]any{"etag": tag, "size": size, "offset": offset, "block": block, "hashes": values}, nil
}

// A recipient can rediscover its own still-valid pairs only. A lookup never
// extends a lease or grants access to a path.
func (l *lanRegistry) locate(c credentials, raw any) (any, error) {
	ids, ok := raw.([]any)
	if !ok || len(ids) == 0 || len(ids) > 8 {
		return nil, bad
	}
	peers := make([]map[string]string, 0, len(ids))
	seen := make(map[string]bool, len(ids))
	l.mu.Lock()
	defer l.mu.Unlock()
	now := time.Now()
	for _, value := range ids {
		id, ok := value.(string)
		if !ok || !lanHex.MatchString(id) || seen[id] {
			return nil, bad
		}
		seen[id] = true
		pair, ok := l.pairs[id]
		if ok && pair.auto == nil && pair.guest == c.u && now.Before(pair.until) {
			peers = append(peers, map[string]string{"pair": id, "address": pair.addr, "fingerprint": pair.fingerprint})
		}
	}
	return map[string]any{"peers": peers}, nil
}

func (l *lanRegistry) api(w http.ResponseWriter, r *http.Request, op string, d map[string]any) error {
	if r.Method != "POST" || (op != "lan-open" && op != "lan-join" && op != "lan-ticket" && op != "lan-redeem" && op != "lan-blocks" && op != "lan-locate" && op != "lan-auto" && op != "lan-folders") {
		return bad
	}
	user, pw, ok := r.BasicAuth()
	if !ok || len(r.Header.Values("Authorization")) != 1 {
		return unauth
	}
	budget := "lan:" + clientIP(r)
	if limited(budget, 2400) {
		return slow
	}
	c := credentials{u: user, p: pw}
	if err := authenticate(r, c); err != nil {
		return err
	}
	// A shared NAT should not impose a single block budget on an entire
	// office. Keep failed logins and rendezvous requests on the IP budget.
	if op == "lan-ticket" || op == "lan-blocks" || op == "lan-redeem" {
		authMu.Lock()
		if v, ok := attempts[budget]; ok && v.n > 0 {
			v.n--
			attempts[budget] = v
		}
		authMu.Unlock()
		if limited("lan-transfer:"+user, 24000) {
			return slow
		}
	}
	if (op == "lan-open" || op == "lan-join") && (limited(op+":"+user, 12) || limited(op+":ip:"+clientIP(r), 150)) {
		return slow
	}
	var out any
	var e error
	switch op {
	case "lan-auto", "lan-folders":
		out, e = l.announce(r, c, op, d)
	case "lan-locate":
		out, e = l.locate(c, d["pairs"])
	case "lan-open":
		out, e = l.open(c, field(d, "address"), field(d, "fingerprint"))
	case "lan-join":
		out, e = l.join(c, field(d, "code"))
	case "lan-ticket":
		out, e = l.issue(r, c, field(d, "pair"), field(d, "path"))
	case "lan-redeem":
		out, e = l.redeem(r, c, field(d, "ticket"), field(d, "fingerprint"))
	case "lan-blocks":
		out, e = l.blocks(r, c, d)
	}
	if e != nil {
		return e
	}
	w.Header().Set("Cache-Control", "no-store")
	respond(w, 200, out)
	return nil
}
