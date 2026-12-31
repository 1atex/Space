package transfer

import (
	"encoding/base64"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

// A DAV fixture with authentication, atomic PUT and create-only MOVE.
type davFixture struct {
	mu   sync.Mutex
	data map[string]string
	puts atomic.Int64
	fail atomic.Bool
}

func (d *davFixture) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	user, pass, ok := r.BasicAuth()
	if !ok || user == "" || pass != "test" {
		w.WriteHeader(401)
		return
	}
	if r.Method == "PROPFIND" {
		if r.Header.Get("Depth") != "0" {
			w.WriteHeader(400)
			return
		}
		w.WriteHeader(207)
		return
	}
	p := r.URL.Path
	if r.Method == "PUT" {
		if d.fail.Load() {
			w.WriteHeader(507)
			return
		}
		b, err := io.ReadAll(r.Body)
		if err != nil || int64(len(b)) != r.ContentLength {
			w.WriteHeader(400)
			return
		}
		d.mu.Lock()
		d.data[p] = string(b)
		d.mu.Unlock()
		d.puts.Add(1)
		w.WriteHeader(201)
		return
	}
	d.mu.Lock()
	defer d.mu.Unlock()
	v, exists := d.data[p]
	if !exists {
		w.WriteHeader(404)
		return
	}
	switch r.Method {
	case "GET", "HEAD":
		w.Header().Set("Content-Length", strconv.Itoa(len(v)))
		if r.Method == "GET" {
			io.WriteString(w, v)
		}
	case "MOVE":
		target, err := url.Parse(r.Header.Get("Destination"))
		if err != nil || target.Host != r.Host || r.Header.Get("Overwrite") != "F" {
			w.WriteHeader(400)
			return
		}
		if _, ok := d.data[target.Path]; ok {
			w.WriteHeader(412)
			return
		}
		d.data[target.Path] = v
		delete(d.data, p)
		w.WriteHeader(201)
	case "DELETE":
		delete(d.data, p)
		w.WriteHeader(204)
	default:
		w.WriteHeader(405)
	}
}

type fixture struct {
	*gateway
	*davFixture
	spool, origin string
	changed       atomic.Int64
}

func createFixture(t *testing.T) *fixture {
	t.Helper()
	d := &davFixture{data: map[string]string{}}
	srv := httptest.NewServer(d)
	t.Cleanup(srv.Close)
	f := &fixture{davFixture: d, spool: t.TempDir(), origin: srv.URL}
	f.restart()
	return f
}
func (f *fixture) restart() {
	f.gateway = New(f.origin, f.spool, func() { f.changed.Add(1) }).(*gateway)
}
func req(id int, action string, off int, b string) *http.Request {
	r := httptest.NewRequest("POST", prefix+"v2/"+action, strings.NewReader(b))
	r.SetBasicAuth(fmt.Sprint("user", id), "test")
	r.Header.Set("X-Space-Session", fmt.Sprintf("%048x", id))
	r.Header.Set("X-Space-Size", strconv.Itoa(off))
	r.Header.Set("X-Space-Path", base64.RawURLEncoding.EncodeToString([]byte(target+strconv.Itoa(id))))
	r.Header.Set("X-Space-Offset", strconv.Itoa(off))
	r.Header.Set("X-Space-Length", "3")
	return r
}
func (f *fixture) call(t *testing.T, r *http.Request, want int) *httptest.ResponseRecorder {
	t.Helper()
	w := httptest.NewRecorder()
	f.gateway.ServeHTTP(w, r)
	if w.Code != want || w.Header().Get("X-Space-Upload") != "2" {
		t.Errorf("%s: got %d want %d", r.URL.Path, w.Code, want)
	}
	return w
}
func (f *fixture) wait(t *testing.T, id, n, want int) {
	t.Helper()
	deadline := time.Now().Add(10 * time.Second)
	for time.Now().Before(deadline) {
		w := httptest.NewRecorder()
		f.gateway.ServeHTTP(w, req(id, "finish", n, ""))
		if w.Code == want {
			return
		}
		if w.Code != 202 {
			t.Errorf("unexpected finish status %d want %d", w.Code, want)
			return
		}
		time.Sleep(15 * time.Millisecond)
	}
	t.Error("finish timed out")
}

func TestV2InterruptedAndRestart(t *testing.T) {
	f := createFixture(t)
	f.call(t, req(1, "start", -1, ""), 200)
	f.call(t, req(1, "chunk", 0, "abc"), 200)
	broken := req(1, "chunk", 3, "de")
	broken.ContentLength = 3
	f.call(t, broken, 400)
	f.call(t, req(1, "read", 1, ""), 416)
	// Crash window: payload tail reached the disk before its receipt.
	file := f.store.file(fmt.Sprintf("%048x", 1), ".part")
	if err := os.WriteFile(file, []byte("abcuncommitted"), 0600); err != nil {
		t.Fatal(err)
	}
	f.restart()
	w := f.call(t, req(1, "start", -1, ""), 200)
	if w.Header().Get("X-Space-Offset") != "3" {
		t.Fatal("lost offset")
	}
	if b, e := os.ReadFile(file); e != nil || string(b) != "abc" {
		t.Fatal("did not roll back tail")
	}
	f.call(t, req(1, "chunk", 0, "abc"), 200)
	f.call(t, req(1, "chunk", 0, "bad"), 409)
	f.call(t, req(1, "chunk", 4, "gap"), 409)
	f.call(t, req(1, "chunk", 3, "def"), 200)
	if f.call(t, req(1, "read", 2, ""), 200).Body.String() != "cde" {
		t.Fatal("range mismatch")
	}
	f.call(t, req(1, "finish", 5, ""), 409)
	f.wait(t, 1, 6, 204)
	if _, err := os.Stat(file); !os.IsNotExist(err) {
		t.Fatal("data copy retained")
	}
	f.restart()
	w = f.call(t, req(1, "read", 0, ""), 409)
	if w.Header().Get("X-Space-Done") != "1" {
		t.Fatal("missing done marker")
	}
	f.call(t, req(1, "cancel", 0, ""), 409)
	f.call(t, req(1, "finish", 6, ""), 204)
	if f.puts.Load() != 1 || f.changed.Load() != 1 || f.data[target+"1"] != "abcdef" {
		t.Fatal("duplicate or lost publication")
	}
}

func TestV2PermissionsAndQuota(t *testing.T) {
	f := createFixture(t)
	f.store.perUser = 5
	f.call(t, req(2, "start", 8, ""), 507)
	f.call(t, req(2, "start", -1, ""), 200)
	f.call(t, req(2, "chunk", 0, "abc"), 200)
	f.call(t, req(2, "chunk", 3, "def"), 507)
	f.SetPolicy(func(user, p string, n int64, write bool) int {
		if n > 3 {
			return 507
		}
		if !write {
			return 403
		}
		return 200
	})
	f.call(t, req(2, "chunk", 3, "x"), 507)
	f.call(t, req(2, "read", 0, ""), 403)
	unauthorized := req(2, "status", 0, "")
	unauthorized.SetBasicAuth("user2", "wrong")
	f.call(t, unauthorized, 401)
	unauthorized.SetBasicAuth("user1", "test")
	f.call(t, unauthorized, 404)
	f.call(t, req(2, "cancel", 0, ""), 204)
	f.call(t, req(2, "status", 0, ""), 404)
	if f.store.total != 0 || f.store.active != 0 {
		t.Fatal("reservation leaked")
	}
}

func TestV2CreateOnlyAndFailureRecovery(t *testing.T) {
	f := createFixture(t)
	f.call(t, req(3, "start", 3, ""), 200)
	f.call(t, req(3, "chunk", 0, "abc"), 200)
	f.fail.Store(true)
	f.wait(t, 3, 3, 507)
	f.fail.Store(false)
	f.restart()
	if f.call(t, req(3, "read", 0, ""), 200).Body.String() != "abc" {
		t.Fatal("data lost on 507")
	}
	f.davFixture.mu.Lock()
	f.data[target+"3"] = "old"
	f.davFixture.mu.Unlock()
	f.wait(t, 3, 3, 412)
	f.call(t, req(3, "cancel", 0, ""), 204)
	f.call(t, req(3, "start", 3, ""), 412)
	start := req(3, "start", 3, "")
	start.Header.Set("X-Space-Overwrite", "1")
	f.call(t, start, 200)
	f.call(t, req(3, "chunk", 0, "abc"), 200)
	f.wait(t, 3, 3, 204)
	if f.data[target+"3"] != "abc" {
		t.Fatal("explicit overwrite failed")
	}
}

func TestV2FortyEightConcurrentClients(t *testing.T) {
	f := createFixture(t)
	const clients = 48
	run := func(work func(int)) {
		var latch sync.WaitGroup
		gate := make(chan struct{})
		for i := 1; i <= clients; i++ {
			latch.Add(1)
			go func(id int) { defer latch.Done(); <-gate; work(id) }(i)
		}
		close(gate)
		latch.Wait()
	}
	run(func(i int) {
		f.call(t, req(i, "start", -1, ""), 200)
		f.call(t, req(i, "chunk", 0, fmt.Sprintf("%03d", i)), 200)
	})
	f.restart()
	run(func(i int) {
		expected := fmt.Sprintf("%03d", i)
		if f.call(t, req(i, "read", 0, ""), 200).Body.String() != expected {
			t.Error("wrong staged bytes")
		}
		f.call(t, req(i, "chunk", 3, "end"), 200)
		f.wait(t, i, 6, 204)
	})
	if f.store.active != 0 || f.store.total != 0 || f.puts.Load() != clients || f.changed.Load() != clients {
		t.Error("incomplete queue")
	}
	f.davFixture.mu.Lock()
	defer f.davFixture.mu.Unlock()
	for i := 1; i <= clients; i++ {
		if f.data[target+strconv.Itoa(i)] != fmt.Sprintf("%03dend", i) {
			t.Errorf("incorrect content for %d", i)
		}
	}
}

func TestV2SharedQuotaIncludesOtherSessionsAndRestart(t *testing.T) {
	f := createFixture(t)
	f.call(t, req(1, "start", -1, ""), 200)
	f.call(t, req(1, "chunk", 0, "abcd"), 200)
	f.restart()
	f.SetPolicy(func(user, p string, n int64, write bool) int {
		if n > 5 {
			return 507
		}
		return 200
	})
	f.call(t, req(2, "start", -1, ""), 200)
	f.call(t, req(2, "chunk", 0, "xy"), 507)
	f.call(t, req(2, "chunk", 0, "x"), 200)
	f.call(t, req(1, "cancel", 0, ""), 204)
	f.call(t, req(2, "chunk", 1, "yz"), 200)
	f.wait(t, 2, 3, 204)
	if f.store.pending["Общая"] != 0 {
		t.Error("shared quota not released")
	}
}

func TestV2ReplayAfterLostCommitResponse(t *testing.T) {
	f := createFixture(t)
	f.call(t, req(1, "start", -1, ""), 200)
	f.call(t, req(1, "chunk", 0, "abc"), 200)
	// Simulate process death after DAV MOVE but before the final receipt rename.
	state := f.store.lookup(fmt.Sprintf("%048x", 1)).state
	state.Publishing = true
	if err := f.store.persist(state); err != nil {
		t.Fatal(err)
	}
	f.davFixture.mu.Lock()
	f.data[target+"1"] = "abc"
	f.davFixture.mu.Unlock()
	f.restart()
	f.wait(t, 1, 3, 204)
	if f.puts.Load() != 0 {
		t.Fatal("retried the already published DAV PUT")
	}
}

func TestV2FullChunkStorageAndPrivateReceipt(t *testing.T) {
	f := createFixture(t)
	f.call(t, req(1, "start", maxChunk, ""), 200)
	w := f.call(t, req(1, "chunk", 0, strings.Repeat("x", maxChunk)), 200)
	if w.Header().Get("X-Space-Offset") != strconv.Itoa(maxChunk) {
		t.Fatal("incorrect 8 MiB boundary")
	}
	f.call(t, req(1, "chunk", maxChunk, "x"), 409)
	f.restart()
	if f.call(t, req(1, "read", maxChunk-3, ""), 200).Body.String() != "xxx" {
		t.Fatal("last bytes missing")
	}
	receiptPath := f.store.file(fmt.Sprintf("%048x", 1), ".json")
	b, e := os.ReadFile(receiptPath)
	if e != nil || strings.Contains(string(b), "test") || strings.Contains(string(b), base64.StdEncoding.EncodeToString([]byte("user1:test"))) {
		t.Fatal("invalid receipt privacy")
	}
	f.call(t, req(1, "cancel", 0, ""), 204)
}

func TestV2ConflictDespiteSimultaneousStart(t *testing.T) {
	f := createFixture(t)
	f.call(t, req(1, "start", -1, ""), 200)
	var group sync.WaitGroup
	statuses := make(chan int, 8)
	for i := range 8 {
		group.Add(1)
		go func(n int) {
			defer group.Done()
			w := httptest.NewRecorder()
			f.gateway.ServeHTTP(w, req(1, "chunk", 0, fmt.Sprintf("%03d", n)))
			statuses <- w.Code
		}(i)
	}
	group.Wait()
	close(statuses)
	successful := 0
	for n := range statuses {
		if n == 200 {
			successful++
		} else if n != 409 {
			t.Errorf("unexpected chunk status %d", n)
		}
	}
	if successful != 1 {
		t.Fatalf("expected one winner, got %d", successful)
	}
	f.call(t, req(1, "cancel", 0, ""), 204)
}
