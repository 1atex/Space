package main

import (
	"context"
	"crypto/rand"
	"embed"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log"
	"net"
	"net/http"
	"net/http/httputil"
	"net/url"
	"os"
	"path"
	"regexp"
	"strconv"
	"strings"
	"sync"
	"time"

	"space/transfer"
)

//go:embed static/*.html static/*.js static/*.css static/*.woff2 static/*.svg static/*.txt static/*.png static/*.webmanifest
var assets embed.FS

func env(key, fallback string) string {
	if x := os.Getenv(key); x != "" {
		return x
	}
	return fallback
}

var domain = strings.ToLower(os.Getenv("SPACE_DOMAIN"))
var davOrigin = strings.TrimRight(env("DAV_ORIGIN", "http://127.0.0.1:19842"), "/")
var apiOrigin = strings.TrimRight(env("SPACE_API", "http://127.0.0.1:19841/api/v2"), "/")
var httpClient = &http.Client{Transport: &http.Transport{DialContext: (&net.Dialer{Timeout: 8 * time.Second, KeepAlive: 30 * time.Second}).DialContext, MaxIdleConnsPerHost: 48, IdleConnTimeout: 60 * time.Second, ResponseHeaderTimeout: 120 * time.Second}, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}

const cookieName = "__Host-space_session"
const apiPrefix = "/_space/api/"

type credentials struct {
	u, p  string
	until time.Time
}
type problem struct {
	code int
	msg  string
}

func (p problem) Error() string { return p.msg }
func fail(w http.ResponseWriter, r *http.Request, e error) {
	p := problem{503, "Нет ответа от хранилища. Повторите позже."}
	if specific, ok := e.(problem); ok {
		p = specific
	}
	if english(r) {
		p.msg = messageEN(p.msg)
	}
	respond(w, p.code, map[string]string{"error": p.msg})
}
func respond(w http.ResponseWriter, n int, v any) {
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.WriteHeader(n)
	_ = json.NewEncoder(w).Encode(v)
}

var authMu sync.Mutex
var sessions = map[string]credentials{}

type counter struct {
	n       int
	expires time.Time
}

var attempts = map[string]counter{}

func limited(key string, n int) bool {
	authMu.Lock()
	defer authMu.Unlock()
	c := attempts[key]
	now := time.Now()
	if now.After(c.expires) {
		c = counter{0, now.Add(time.Minute)}
	}
	if c.n >= n || len(attempts) >= 30000 {
		return true
	}
	c.n++
	attempts[key] = c
	return false
}
func housekeeping() {
	for now := range time.Tick(time.Minute) {
		authMu.Lock()
		for k, v := range sessions {
			if v.until.Before(now) {
				delete(sessions, k)
			}
		}
		for k, v := range attempts {
			if v.expires.Before(now) {
				delete(attempts, k)
			}
		}
		authMu.Unlock()
		dropCleanup(now)
		sendCleanup(now)
		if err := deliveries.cleanup(now); err != nil {
			log.Print("Veldisk: Delivery cleanup unavailable")
		}
		noticeCleanup(now)
		lan.expire(now)
		devices.expire(now)
		live.expire(now)
		if historyJournal != nil {
			if err := historyJournal.expire(now); err != nil {
				log.Print("Space: history cleanup unavailable")
			}
		}
		if err := installations.expire(now); err != nil {
			log.Print("Space: client registry cleanup unavailable")
		}
	}
}
func token() string { var x [32]byte; rand.Read(x[:]); return hex.EncodeToString(x[:]) }
func sid(r *http.Request) string {
	c, e := r.Cookie(cookieName)
	if e == nil {
		return c.Value
	}
	return ""
}
func clientIP(r *http.Request) string {
	if ip := net.ParseIP(r.Header.Get("X-Real-IP")); ip != nil {
		return ip.String()
	}
	host, _, _ := net.SplitHostPort(r.RemoteAddr)
	return host
}

var loginRE = regexp.MustCompile("^[a-z0-9][a-z0-9_-]{0,62}$")
var unauth = problem{401, "Проверьте логин и пароль."}
var denied = problem{403, "Нет доступа к этой операции."}
var bad = problem{400, "Проверьте введённые данные."}
var slow = problem{429, "Слишком много запросов. Повторите позже."}

func authenticate(r *http.Request, c credentials) error {
	if !loginRE.MatchString(c.u) || c.p == "" || len(c.p) > 1024 || strings.ContainsAny(c.p, "\x00\r\n") {
		return unauth
	}
	ctx, cancel := context.WithTimeout(r.Context(), 13*time.Second)
	defer cancel()
	req, e := http.NewRequestWithContext(ctx, "PROPFIND", davOrigin+"/", nil)
	if e != nil {
		return e
	}
	req.SetBasicAuth(c.u, c.p)
	req.Header.Set("Depth", "0")
	req.Header.Set("X-Real-IP", clientIP(r))
	res, e := httpClient.Do(req)
	if e != nil {
		return e
	}
	defer res.Body.Close()
	io.Copy(io.Discard, io.LimitReader(res.Body, 65536))
	switch res.StatusCode {
	case 207:
		return nil
	case 401, 404:
		return unauth
	case 403, 429:
		return slow
	}
	return errors.New("dav login")
}

type folderInfo struct {
	ID                    string `json:"id"`
	Name                  string
	WorkspaceID           string `json:"workspaceId"`
	Kind                  string `json:"kind"`
	Role                  string
	QuotaBytes, UsedBytes int64
}
type accountInfo struct {
	Owner   bool
	Folders []folderInfo
	expiry  time.Time
}

var policies = map[string]accountInfo{}
var rightsMu sync.Mutex
var fetchMu [32]sync.Mutex
var generation uint64

func rights(login string) (accountInfo, error) {
	if !loginRE.MatchString(login) {
		return accountInfo{}, denied
	}
	var index byte
	for i := range login {
		index = index*31 + login[i]
	}
	m := &fetchMu[index%32]
	m.Lock()
	defer m.Unlock()
	rightsMu.Lock()
	v, ok := policies[login]
	gen := generation
	rightsMu.Unlock()
	if ok && time.Now().Before(v.expiry) {
		return v, nil
	}
	p, err := profile(login)
	if err != nil {
		return accountInfo{}, denied
	}
	raw, err := json.Marshal(p)
	if err != nil {
		return accountInfo{}, err
	}
	var a accountInfo
	if err = json.Unmarshal(raw, &a); err != nil {
		return a, err
	}
	a.expiry = time.Now().Add(10 * time.Second)
	rightsMu.Lock()
	defer rightsMu.Unlock()
	if gen != generation {
		return a, slow
	}
	policies[login] = a
	return a, nil
}
func checkPolicy(user, file string, growth int64, write bool) int {
	a, e := rights(user)
	if e != nil {
		if v, ok := e.(problem); ok {
			return v.code
		}
		return 503
	}
	top, _, _ := strings.Cut(strings.TrimPrefix(file, "/"), "/")
	for _, f := range a.Folders {
		if f.Name != top {
			continue
		}
		if write && f.Role != "write" {
			return 403
		}
		if growth > 0 && growth > f.QuotaBytes-f.UsedBytes {
			return 507
		}
		return 200
	}
	return 403
}

var eventMu sync.Mutex
var revision = token()
var event = make(chan struct{})

func changed() {
	eventMu.Lock()
	defer eventMu.Unlock()
	revision = token()
	close(event)
	event = make(chan struct{})
}
func notifyChange() {
	syncNoticeGrants()
	live.policyChanged()
	rightsMu.Lock()
	generation++
	policies = map[string]accountInfo{}
	rightsMu.Unlock()
	changed()
}
func observe(w http.ResponseWriter, r *http.Request) {
	eventMu.Lock()
	rev, ch := revision, event
	eventMu.Unlock()
	if rev == r.URL.Query().Get("since") {
		select {
		case <-ch:
		case <-time.After(32 * time.Second):
		case <-r.Context().Done():
			return
		}
		eventMu.Lock()
		rev = revision
		eventMu.Unlock()
	}
	respond(w, 200, map[string]string{"revision": rev})
}
func field(d map[string]any, k string) string { s, _ := d[k].(string); return s }
func handleAPI(w http.ResponseWriter, r *http.Request) error {
	if origin := r.Header.Get("Origin"); (origin != "" && origin != "https://"+domain) || r.Header.Get("Sec-Fetch-Site") == "cross-site" {
		return denied
	}
	op := strings.TrimPrefix(r.URL.Path, apiPrefix)
	method := r.Method
	if strings.HasPrefix(op, "send/") {
		return sendAPI(w, r, strings.TrimPrefix(op, "send/"))
	}
	if op == "update" && method == "GET" {
		serveUpdate(w, r)
		return nil
	}
	if method != "GET" && r.Header.Get("X-Space") != "1" {
		return denied
	}
	ready := method == "POST" && (op == "ready-folder" || op == "ready-people")
	d := map[string]any{}
	if method == "POST" {
		if strings.ToLower(strings.TrimSpace(strings.Split(r.Header.Get("Content-Type"), ";")[0])) != "application/json" {
			return bad
		}
		if !ready && !strings.HasPrefix(op, "team-") {
			data, e := io.ReadAll(http.MaxBytesReader(w, r.Body, 32768))
			if e != nil || json.Unmarshal(data, &d) != nil || d == nil {
				return bad
			}
		}
	} else if method != "GET" && (method != "PUT" || op != "upload") {
		return bad
	}
	ip := clientIP(r)
	if op == "setup-check" || op == "setup" || op == "brand" {
		return setupAPI(w, r, op, d)
	}
	if op != "login" && op != "join" && op != "logout" {
		if e := resumeBrowser(r); e != nil {
			return e
		}
	}
	if strings.HasPrefix(op, "mfa-") {
		return mfaAPI(w, r, op, d)
	}
	if op == "devices" || strings.HasPrefix(op, "device-") {
		return devices.api(w, r, op, d)
	}
	if strings.HasPrefix(op, "lan-") {
		return lan.api(w, r, op, d)
	}
	if strings.HasPrefix(op, "quick-") {
		return quickAPI(w, r, op, d)
	}
	if method == "POST" && op == "logout" {
		if e := session(w, r, credentials{}, false); e != nil {
			return e
		}
		respond(w, 200, map[string]bool{"ok": true})
		return nil
	}
	if method == "POST" && op == "inspect" {
		if limited(op+ip, 150) {
			return slow
		}
		res, e := membership(op, d)
		if e != nil {
			return problem{400, e.Error()}
		}
		respond(w, 200, res)
		return nil
	}
	if method == "POST" && (op == "join" || op == "login") {
		if limited(op+ip, 90) {
			return slow
		}
		label := strings.TrimSpace(field(d, "username"))
		d["username"] = canonicalLogin(label)
		c := credentials{u: field(d, "username"), p: field(d, "password")}
		var res map[string]any
		var e error
		if op == "join" {
			res, e = membership(op, d)
		} else {
			if e = authenticate(r, c); e != nil {
				return e
			}
			res, e = profile(c.u)
		}
		if e != nil {
			return problem{400, e.Error()}
		}
		if op == "join" {
			notifyChange()
		}
		if e = mfaSession(w, r, c, d); e != nil {
			return e
		}
		if e = initialSpelling(c.u, label); e != nil {
			return e
		}
		res["displayName"] = displayName(c.u)
		respond(w, 200, res)
		return nil
	}
	authMu.Lock()
	c, ok := sessions[sid(r)]
	authMu.Unlock()
	basic := false
	delivery := op == "deliveries" || op == "delivery-create" || op == "delivery-confirm" || op == "delivery-revoke" || op == "delivery-download" || op == "delivery-manifest"
	collab := delivery || ready || method == "GET" && (op == "search" || op == "versions" || op == "notifications") || method == "POST" && (op == "recover-version" || op == "editing" || op == "notify-file" || op == "notifications")
	if collab || method == "GET" && (op == "profile" || op == "events") {
		if u, p, yes := r.BasicAuth(); yes {
			c = credentials{u: u, p: p}
			basic = true
		}
	}
	if !basic && (!ok || time.Now().After(c.until)) {
		return unauth
	}
	if collab || method == "GET" && (op == "profile" || op == "events") {
		stream := basic && op == "events" && r.URL.Query().Get("live") == "1"
		if basic && !stream && limited(op+ip, 800) {
			return slow
		}
		// Reserve an attempt before authentication. Successful live clients
		// behind the same NAT have independent budgets.
		key := "live-auth:" + ip
		if stream && limited(key, 800) {
			return slow
		}
		if e := authenticate(r, c); e != nil {
			return e
		}
		switch op {
		case "deliveries", "delivery-create", "delivery-revoke", "delivery-download", "delivery-manifest", "delivery-confirm":
			return deliveryAPI(w, r, c, op, d)
		case "ready-people", "ready-folder":
			return readyAPI(w, r, c, op)
		case "notify-file":
			return notifyFileAPI(w, r, c, d)
		case "notifications":
			return noticeAPI(w, r, c, d)
		case "search":
			return searchAPI(w, r, c)
		case "versions", "recover-version":
			return versionAPI(w, r, c, op, d)
		case "editing":
			return live.editAPI(w, c, d)
		}
		if stream {
			authMu.Lock()
			if v, ok := attempts[key]; ok && v.n > 0 {
				v.n--
				attempts[key] = v
			}
			authMu.Unlock()
			if limited("live-user:"+c.u, 1200) {
				return slow
			}
		}
		credential, _ := r.Context().Value(deviceContextKey{}).(string)
		if basic && r.Header.Get("X-Space-Update-Rejected") != "" {
			recordRollback(r.Header)
		}
		if basic && installations.record(c.u, r.Header, time.Now(), credential) {
			// Events carry only the opaque revision. A regular heartbeat
			// must never wake all clients and trigger another event loop.
			changed()
		}
		if op == "events" {
			if r.URL.Query().Get("live") == "1" {
				return live.serve(w, r, c)
			}
			observe(w, r)
			return nil
		}
		res, e := profile(c.u)
		if e != nil {
			return problem{400, e.Error()}
		}
		if basic {
			if e = initialSpelling(c.u, r.Header.Get("X-Space-Name-Case")); e != nil {
				return e
			}
		}
		res["displayName"] = displayName(c.u)
		respond(w, 200, res)
		return nil
	}
	if method == "POST" && (op == "name-case" || op == "logout-all") {
		if e := authenticate(r, c); e != nil {
			return e
		}
		if op == "logout-all" {
			if e := forgetBrowsers(c.u); e != nil {
				return e
			}
			if e := session(w, r, credentials{}, false); e != nil {
				return e
			}
		} else {
			if e := setDisplayName(c.u, field(d, "displayName")); e != nil {
				return e
			}
			changed()
		}
		respond(w, 200, map[string]bool{"ok": true})
		return nil
	}
	if method == "POST" && op == "workspace-accept" {
		if limited(op+":"+c.u, 50) {
			return slow
		}
		if e := authenticate(r, c); e != nil {
			return e
		}
		result, e := membership(op, map[string]any{"username": c.u, "token": field(d, "token")})
		if e != nil {
			return problem{400, e.Error()}
		}
		notifyChange()
		respond(w, 200, result)
		return nil
	}
	if op == "shared" || strings.HasPrefix(op, "shared-") {
		return sharedAPI(w, r, c, op, d)
	}
	if op == "autoswarm" {
		return lan.manageAuto(w, r, c, d)
	}
	if strings.HasPrefix(op, "team-") {
		return teamAPI(w, r, c, op)
	}
	if op == "groups" || strings.HasPrefix(op, "group-") {
		return groupAPI(w, r, c, op, d)
	}
	if op == "backups" {
		return backupsAPI(w, r, c, d)
	}
	if op == "server-health" && method == "GET" {
		if e := authenticate(r, c); e != nil {
			return e
		}
		a, e := rights(c.u)
		if e != nil || !a.Owner {
			return denied
		}
		if limited("health:"+c.u, 60) {
			return slow
		}
		respond(w, 200, healthSnapshot(a))
		return nil
	}
	if op == "drops" || op == "drop-create" || op == "drop-revoke" || op == "drop-report" {
		return dropOwner(w, r, c, op, d)
	}
	if method == "POST" && op == "workspace-publish" {
		return workspacePublish(w, r, c, d)
	}
	if method == "GET" && (op == "people" || op == "workspaces") || method == "POST" && (op == "invite" || op == "member" || op == "revoke" || op == "workspace-create" || op == "workspace-member") {
		if e := authenticate(r, c); e != nil {
			return e
		}
		a, e := rights(c.u)
		if e != nil || !a.Owner {
			return denied
		}
		var res map[string]any
		if op == "people" {
			res, e = people()
			if e == nil {
				addClientVersions(res)
			}
		} else {
			if (op == "invite" || op == "workspace-create" || op == "workspace-member") && limited(op+c.u, 75) {
				return slow
			}
			res, e = membership(op, d)
		}
		if e != nil {
			return problem{400, e.Error()}
		}
		if op == "workspace-create" {
			notifyChange()
		}
		if op == "member" || op == "workspace-member" {
			if e := forgetBrowsers(field(d, "username")); e != nil {
				return e
			}
			notifyChange()
		}
		respond(w, 200, res)
		return nil
	}
	switch op {
	case "history", "trash", "restore", "purge":
		return historyAPI(w, r, c, op, d)
	}
	return files(w, r, op, c, d)
}
func secure(w http.ResponseWriter) {
	h := w.Header()
	h.Set("X-Content-Type-Options", "nosniff")
	h.Set("Referrer-Policy", "no-referrer")
	h.Set("X-Frame-Options", "DENY")
	h.Set("Cache-Control", "private, no-store")
	h.Set("Content-Security-Policy", "default-src 'none'; manifest-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; font-src 'self'; img-src 'self' data:; connect-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'")
}
func static(w http.ResponseWriter, r *http.Request) {
	if r.Method != "GET" && r.Method != "HEAD" {
		http.Error(w, "method", 405)
		return
	}
	p := r.URL.Path
	if p == "/" && strings.Contains(r.Header.Get("Accept"), "text/html") {
		http.Redirect(w, r, "/space/landing.html", http.StatusFound)
		return
	}
	if p == "/" || p == "/web/client" || p == "/web/client/" || p == "/web/client/login" || p == "/space" {
		http.Redirect(w, r, "/space/", 302)
		return
	}
	if !strings.HasPrefix(p, "/space/") {
		http.NotFound(w, r)
		return
	}
	name := strings.TrimPrefix(p, "/space/")
	if name == "" {
		name = "index.html"
	}
	if name != path.Base(name) {
		http.NotFound(w, r)
		return
	}
	if name == "Space.exe" {
		serveInstaller(w, r)
		return
	}
	b, e := assets.ReadFile("static/" + name)
	if e != nil {
		http.NotFound(w, r)
		return
	}
	types := map[string]string{".js": "application/javascript; charset=utf-8", ".html": "text/html; charset=utf-8", ".css": "text/css; charset=utf-8", ".woff2": "font/woff2", ".svg": "image/svg+xml", ".png": "image/png", ".webmanifest": "application/manifest+json", ".txt": "text/plain; charset=utf-8"}
	w.Header().Set("Content-Type", types[path.Ext(name)])
	w.Header().Set("Content-Length", strconv.Itoa(len(b)))
	if r.Method != "HEAD" {
		w.Write(b)
	}
}
func handler() http.Handler {
	gateway := transfer.New(davOrigin, env("SPACE_SPOOL", "/spool"), changed)
	gateway.(interface {
		SetActivity(func(string, string, string, int64, int64))
	}).SetActivity(live.uploading)
	gateway.(transfer.Authorizer).SetPolicy(checkPolicy)
	gateway.(transfer.Publisher).SetPublishHook(beginPublish)
	quickConnect(gateway)
	upstream, e := url.Parse(davOrigin)
	if e != nil {
		panic(e)
	}
	proxy := &httputil.ReverseProxy{Rewrite: func(p *httputil.ProxyRequest) {
		p.SetURL(upstream)
		p.Out.Header.Set("X-Real-IP", clientIP(p.In))
		p.Out.Header.Del("Cookie")
		p.Out.Header.Del("X-Space-Update-State")
		p.Out.Header.Del("X-Space-Update-Rejected")
		p.Out.Header.Del("X-Space-Update-Group")
		p.Out.Header.Del("X-Space-Update-Channel")
		p.Out.Header.Del("X-Space-Update-Version")
		p.Out.Header.Del("X-Space-Update-Next")
		p.Out.Header.Del("X-Space-Device")
		p.Out.Header.Del("X-Space-Mounted")
		if dst := p.In.Header.Get("Destination"); dst != "" {
			if u, e := url.Parse(dst); e == nil && strings.EqualFold(u.Host, domain) {
				u.Host = upstream.Host
				u.Scheme = upstream.Scheme
				p.Out.Header.Set("Destination", u.String())
			}
		}
	}, ModifyResponse: func(resp *http.Response) error {
		resp.Header.Set("Content-Security-Policy", "sandbox; default-src 'none'; frame-ancestors 'none'")
		return nil
	}}
	slots := make(chan struct{}, 160)
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		secure(w)
		if !strings.EqualFold(r.Host, domain) {
			http.Error(w, "host", 400)
			return
		}
		isDevice, err := devices.resolve(r)
		if err != nil {
			fail(w, r, err)
			return
		}
		if err := mfaGate(w, r, isDevice); err != nil {
			fail(w, r, err)
			return
		}
		switch {
		case strings.HasPrefix(r.URL.Path, apiPrefix+"dav/"):
			p := strings.TrimPrefix(r.URL.Path, apiPrefix+"dav")
			if !isDevice || (r.Method != "PROPFIND" && r.Method != "GET" && r.Method != "HEAD") ||
				!validPath(strings.TrimSuffix(p, "/"), false) && p != "/" || strings.HasPrefix(p, "/_space/") {
				fail(w, r, denied)
				return
			}
			r.URL.Path = p
			r.URL.RawPath = ""
			r.URL.RawQuery = ""
			proxy.ServeHTTP(w, r)
		case strings.HasPrefix(r.URL.Path, "/_space/upload/"):
			gateway.ServeHTTP(w, r)
		case strings.HasPrefix(r.URL.Path, apiPrefix+"inbox/"):
			dropPublic(w, r)
		case strings.HasPrefix(r.URL.Path, apiPrefix):
			if r.URL.Path != apiPrefix+"events" {
				select {
				case slots <- struct{}{}:
					defer func() { <-slots }()
				default:
					fail(w, r, slow)
					return
				}
			}
			if e := handleAPI(w, r); e != nil {
				fail(w, r, e)
			}
		case r.Method == "PUT" || r.Method == "MKCOL" || r.Method == "MOVE" || r.Method == "DELETE" || r.Method == "COPY":
			historyDAV(w, r, proxy)
		case mfaDAVRead(r):
			proxy.ServeHTTP(w, r)
		default:
			static(w, r)
		}
	})
}

const serverVersion = "0.26.0"

func main() {
	if len(os.Args) == 2 && os.Args[1] == "--health" {
		req, _ := http.NewRequest("HEAD", "http://127.0.0.1:8090/space/", nil)
		req.Host = domain
		httpClient.Timeout = 4 * time.Second
		res, e := httpClient.Do(req)
		if e != nil || res.StatusCode != 200 {
			os.Exit(1)
		}
		res.Body.Close()
		return
	}
	if domain == "" {
		log.Fatal("SPACE_DOMAIN required")
	}
	var err error
	historyJournal, err = openHistory(env("SPACE_SPOOL", "/spool"))
	if err != nil {
		log.Fatal("Space: history storage: ", err)
	}
	defer historyJournal.db.Close()
	if err = initNotices(historyJournal.db); err != nil {
		log.Fatal("Space: notifications: ", err)
	}
	if err = initMFA("secrets/mfa.sqlite3"); err != nil {
		log.Fatal("Space: MFA: ", err)
	}
	syncNoticeGrants()
	go housekeeping()
	go runArchiveCleanup()
	server := http.Server{Addr: env("SPACE_LISTEN", ":8090"), Handler: monitorPortal(handler()), ReadHeaderTimeout: 10 * time.Second, IdleTimeout: 60 * time.Second, MaxHeaderBytes: 65536}
	fmt.Println("Space", serverVersion, server.Addr)
	log.Fatal(server.ListenAndServe())
}
