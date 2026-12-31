// Space transfer gateway. Only expose /_space/upload/ through a TLS reverse proxy.
// WebDAV owns all filesystem operations, ACL checks, quotas and atomic publication.
package transfer

import (
	"context"
	"crypto/rand"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"io"
	"net"
	"net/http"
	"net/url"
	"path"
	"strconv"
	"strings"
	"sync"
	"time"
	"unicode/utf8"
)

const prefix = "/_space/upload/"
const maxSessions = 64
const perUser = 3

type gateway struct {
	onActivity   func(string, string, string, int64, int64)
	beginPublish func(context.Context, string, string, string, string, bool, int64) (func(bool), int)
	onCancel     func(string, string) error
	onRecovery   func(context.Context, string, string, string) (func(bool), error)
	store        *store
	changed      func()
	policy       func(user, path string, growth int64, write bool) int
	origin       string
	http         *http.Client
	chunkSize    int64
	idle         time.Duration
	probes       chan struct{}
	mu           sync.Mutex
	sessions     map[string]*session
}

type session struct {
	auth, user [32]byte
	total      int64
	offset     int64 // protected by gateway.mu
	busy       bool  // protected by gateway.mu
	ctx        context.Context
	cancel     context.CancelFunc
	writer     *io.PipeWriter
	idle       *time.Timer
	result     chan int
}

func newGateway(origin string) *gateway {
	u, err := url.Parse(origin)
	if err != nil || (u.Scheme != "http" && u.Scheme != "https") || u.Hostname() == "" || u.User != nil ||
		(u.Path != "" && u.Path != "/") || u.RawQuery != "" || u.ForceQuery || u.Fragment != "" {
		panic("invalid DAV_ORIGIN")
	}
	transport := &http.Transport{
		DialContext:     (&net.Dialer{Timeout: 10 * time.Second, KeepAlive: 30 * time.Second}).DialContext,
		IdleConnTimeout: 45 * time.Second, ResponseHeaderTimeout: 90 * time.Second,
		TLSHandshakeTimeout: 10 * time.Second, DisableCompression: true,
	}
	return &gateway{
		origin:    u.Scheme + "://" + u.Host,
		http:      &http.Client{Transport: transport, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }},
		chunkSize: 16 << 20, idle: 3 * time.Minute, probes: make(chan struct{}, maxSessions),
		sessions: make(map[string]*session),
	}
}

func validPath(p string) bool {
	if len(p) < 2 || len(p) > 4096 || p[0] != '/' || path.Clean(p) != p || !utf8.ValidString(p) || strings.Contains(p, "\\") {
		return false
	}
	for _, c := range p {
		if c < 32 || c == 127 {
			return false
		}
	}
	return true
}

func (g *gateway) davRequest(ctx context.Context, method, p, auth string, body io.Reader) *http.Request {
	// Preserve the configured authority. A path is never treated as a URL.
	escaped := (&url.URL{Path: p}).EscapedPath()
	req, err := http.NewRequestWithContext(ctx, method, g.origin+escaped, body)
	if err != nil {
		panic("invalid internal WebDAV request")
	}
	req.Header.Set("Authorization", auth)
	return req
}

func (g *gateway) upstream(req *http.Request) int {
	resp, err := g.http.Do(req)
	if err != nil {
		return http.StatusBadGateway
	}
	defer resp.Body.Close()
	_, _ = io.Copy(io.Discard, io.LimitReader(resp.Body, 65536))
	code := resp.StatusCode
	if code >= 400 && code <= 599 {
		return code
	}
	if req.Method == "PROPFIND" && code == 207 {
		return 204
	}
	if (req.Method == "PUT" || req.Method == "MOVE" || req.Method == "DELETE") && (code == 200 || code == 201 || code == 204) {
		return 204
	}
	return http.StatusBadGateway
}

func (g *gateway) start(w http.ResponseWriter, r *http.Request, user string) {
	raw, err := base64.RawURLEncoding.Strict().DecodeString(r.Header.Get("X-Space-Path"))
	p := string(raw)
	if r.ContentLength != 0 || err != nil || !validPath(p) {
		w.WriteHeader(400)
		return
	}
	total, err := strconv.ParseInt(r.Header.Get("X-Space-Size"), 10, 64)
	if err != nil || total <= 0 || total > maxFile {
		w.WriteHeader(400)
		return
	}
	select {
	case g.probes <- struct{}{}:
		defer func() { <-g.probes }()
	default:
		w.WriteHeader(429)
		return
	}
	auth := r.Header.Get("Authorization")
	parent := path.Dir(p)
	if parent != "/" {
		parent += "/"
	}
	ctx, stop := context.WithTimeout(r.Context(), 20*time.Second)
	defer stop()
	check := g.davRequest(ctx, "PROPFIND", parent, auth, nil)
	check.Header.Set("Depth", "0")
	if code := g.upstream(check); code != 204 {
		w.WriteHeader(code)
		return
	}
	if code := g.allowed(user, p, 0, true); code != 200 {
		w.WriteHeader(code)
		return
	}
	if r.Context().Err() != nil {
		return
	}

	var nonce [24]byte
	rand.Read(nonce[:])
	id := hex.EncodeToString(nonce[:])
	userKey := sha256.Sum256([]byte(strings.ToLower(user)))
	g.mu.Lock()
	n := 0
	for _, s := range g.sessions {
		if userKey == s.user {
			n++
		}
	}
	if n >= perUser || len(g.sessions) >= maxSessions {
		g.mu.Unlock()
		w.WriteHeader(429)
		return
	}

	// The upstream lives across many independent client requests.
	lifetime, cancel := context.WithTimeout(context.Background(), 24*time.Hour)
	reader, writer := io.Pipe()
	s := &session{ctx: lifetime, cancel: cancel, total: total, user: userKey, auth: sha256.Sum256([]byte(auth)),
		writer: writer, idle: time.AfterFunc(g.idle, cancel), result: make(chan int, 1)}
	g.sessions[id] = s
	g.mu.Unlock()
	context.AfterFunc(lifetime, func() {
		s.idle.Stop()
		reader.CloseWithError(lifetime.Err())
		writer.CloseWithError(lifetime.Err())
		g.mu.Lock()
		delete(g.sessions, id)
		g.mu.Unlock()
	})
	end, status := g.begin(lifetime, user, p, auth, "", true, total)
	if status != 200 {
		cancel()
		w.WriteHeader(status)
		return
	}
	put := g.davRequest(lifetime, "PUT", p, auth, reader)
	put.ContentLength = total
	put.Header.Set("Content-Type", "application/octet-stream")
	go func() {
		status := g.upstream(put)
		end(status == 204)
		if status == 204 && g.changed != nil {
			g.changed()
		}
		s.result <- status
		reader.CloseWithError(io.ErrClosedPipe)
	}()
	w.Header().Set("Content-Type", "text/plain; charset=utf-8")
	w.WriteHeader(201)
	if _, err := io.WriteString(w, id); err != nil {
		cancel()
	}
}

type activeWriter struct {
	s       *session
	timeout time.Duration
}

func (a activeWriter) Write(b []byte) (int, error) {
	n, err := a.s.writer.Write(b)
	if n > 0 {
		a.s.idle.Reset(a.timeout)
	}
	return n, err
}

func (g *gateway) chunk(r *http.Request, abort bool) int {
	id := r.Header.Get("X-Space-Session")
	auth := sha256.Sum256([]byte(r.Header.Get("Authorization")))
	g.mu.Lock()
	s := g.sessions[id]
	if s == nil || s.auth != auth || s.ctx.Err() != nil {
		g.mu.Unlock()
		return 404
	}
	if abort {
		g.mu.Unlock()
		s.cancel()
		return 204
	}
	offset, err := strconv.ParseInt(r.Header.Get("X-Space-Offset"), 10, 64)
	if err != nil || s.busy || offset != s.offset {
		g.mu.Unlock()
		return 409
	}
	length := min(g.chunkSize, s.total-offset)
	if r.ContentLength != length || length <= 0 {
		g.mu.Unlock()
		return 400
	}
	s.busy = true
	g.mu.Unlock()

	// Do not buffer an entire chunk. Every write waits for the DAV PUT reader.
	s.idle.Reset(g.idle)
	stop := context.AfterFunc(r.Context(), s.cancel)
	defer stop()
	_, err = io.CopyN(activeWriter{s, g.idle}, r.Body, length)
	if err != nil || offset+length == s.total {
		defer s.cancel()
		if err == nil {
			s.writer.Close()
		} else {
			s.writer.CloseWithError(err)
		}
		select {
		case code := <-s.result:
			if err != nil && code == 204 {
				return 502
			}
			return code
		case <-s.ctx.Done():
			return 504
		}
	}
	g.mu.Lock()
	s.offset += length
	s.busy = false
	g.mu.Unlock()
	return 204
}

func (g *gateway) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	w.Header().Set("Cache-Control", "no-store")
	v2 := strings.HasPrefix(r.URL.Path, prefix+"v2/")
	if v2 {
		w.Header().Set("X-Space-Upload", "2")
	} else {
		w.Header().Set("X-Space-Upload", "1")
	}
	if r.Method != "POST" {
		w.WriteHeader(405)
		return
	}
	if r.URL.RawQuery != "" || r.URL.RawPath != "" || r.Header.Get("Origin") != "" {
		w.WriteHeader(400)
		return
	}
	user, password, ok := r.BasicAuth()
	if !ok || user == "" || password == "" || len(r.Header.Values("Authorization")) != 1 {
		w.WriteHeader(401)
		return
	}
	if v2 {
		if g.store == nil {
			w.WriteHeader(503)
			return
		}
		if code := g.resumable(w, r, user); code != 0 {
			w.WriteHeader(code)
		}
		return
	}
	switch r.URL.Path {
	case prefix + "start":
		g.start(w, r, user)
	case prefix + "chunk":
		w.WriteHeader(g.chunk(r, false))
	case prefix + "cancel":
		if r.ContentLength != 0 {
			w.WriteHeader(400)
			return
		}
		w.WriteHeader(g.chunk(r, true))
	default:
		w.WriteHeader(404)
	}
}
