package transfer

import (
	"bytes"
	"crypto/sha256"
	"encoding/base64"
	"encoding/binary"
	"fmt"
	"net/http"
	"net/http/httptest"
	"os"
	"strconv"
	"strings"
	"testing"
	"time"
)

func deltaRequest(id int, op string, off int, block string) *http.Request {
	body := ""
	if op == "chunk" {
		body = block
	}
	r := req(id, op, off, body)
	sum := sha256.Sum256([]byte(block))
	r.Header.Set("X-Space-Length", strconv.Itoa(len(block)))
	r.Header.Set("X-Space-Chunk-SHA256", base64.StdEncoding.EncodeToString(sum[:]))
	return r
}

func TestDeltaOverwrite(t *testing.T) {
	f := createFixture(t)
	const size = 2 << 20
	a, b, c := strings.Repeat("a", size), strings.Repeat("b", size), strings.Repeat("c", size)
	old := a + b + c
	f.data[target+"1"] = old
	dav := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Method != "GET" {
			f.davFixture.ServeHTTP(w, r)
			return
		}
		u, pass, _ := r.BasicAuth()
		if u != "user1" || pass != "test" || r.URL.Path != target+"1" || r.Header.Get("Range") == "" {
			t.Error("unscoped source request")
			w.WriteHeader(403)
			return
		}
		http.ServeContent(w, r, "file.bin", time.Time{}, strings.NewReader(old))
	}))
	defer dav.Close()
	f.origin = dav.URL
	f.restart()

	start := req(1, "start", len(old), "")
	start.Header.Set("X-Space-Overwrite", "1")
	h := f.call(t, start, 200).Header()
	if h.Get("X-Space-Delta") != "1" || h.Get("X-Space-Delta-Base") != strconv.Itoa(len(old)) {
		t.Fatal(h)
	}
	first := deltaRequest(1, "reuse", 0, a)
	first.Header.Set("X-Space-Path", base64.RawURLEncoding.EncodeToString([]byte(target+"2")))
	f.call(t, first, 200)
	f.restart()
	f.call(t, deltaRequest(1, "reuse", 0, a), 200)
	f.call(t, deltaRequest(1, "reuse", 0, c), 409)
	edited := "x" + b[1:]
	miss := f.call(t, deltaRequest(1, "reuse", size, edited), 204)
	if miss.Header().Get("X-Space-Offset") != strconv.Itoa(size) || miss.Header().Get("X-Space-Done") != "0" || f.store.total != size {
		t.Fatal("miss consumed bytes")
	}
	f.call(t, deltaRequest(1, "chunk", size, edited), 200)
	f.call(t, deltaRequest(1, "reuse", 2*size, c), 200)
	f.wait(t, 1, len(old), 204)
	if f.data[target+"1"] != a+edited+c {
		t.Fatal("bad published content")
	}
	if _, err := os.Stat(f.store.file(first.Header.Get("X-Space-Session"), ".blocks")); !os.IsNotExist(err) {
		t.Fatal("index retained after publication")
	}
	t.Logf("%d bytes uploaded, %d bytes reused, %d bytes published", size, size*2, len(old))
}

func TestDeltaSessionBounds(t *testing.T) {
	f := createFixture(t)
	f.call(t, req(1, "start", -1, ""), 200)
	f.call(t, deltaRequest(1, "chunk", 0, "abc"), 200)
	f.call(t, req(2, "start", -1, ""), 200)
	f.call(t, deltaRequest(2, "reuse", 0, "abc"), 204)
	r := deltaRequest(1, "reuse", 3, "abc")
	r.SetBasicAuth("user2", "test")
	f.call(t, r, 404)
	r.SetBasicAuth("user1", "invalid")
	f.call(t, r, 401)
	r.SetBasicAuth("user1", "test")
	f.SetPolicy(func(user, path string, growth int64, write bool) int { return 403 })
	f.call(t, r, 403)
	f.SetPolicy(nil)
	f.store.perUser = 5
	f.call(t, r, 507)
	f.restart()
	f.call(t, r, 200)
	f.call(t, r, 200)
	if f.store.total != 6 || f.call(t, req(1, "read", 3, ""), 200).Body.String() != "abc" {
		t.Fatal("resume accounting")
	}
	f.call(t, deltaRequest(1, "reuse", 4, "abc"), 409)
	f.call(t, deltaRequest(1, "reuse", 7, "abc"), 409)
	f.call(t, req(1, "cancel", 0, ""), 204)
	if _, err := os.Stat(f.store.file(r.Header.Get("X-Space-Session"), ".blocks")); !os.IsNotExist(err) {
		t.Fatal("index retained after cancellation")
	}
}

func TestDeltaValidatesSources(t *testing.T) {
	f := createFixture(t)
	f.call(t, req(1, "start", -1, ""), 200)
	f.call(t, deltaRequest(1, "chunk", 0, "abc"), 200)
	index := f.store.file(fmt.Sprintf("%048x", 1), ".blocks")
	fake := sha256.Sum256([]byte("xyz"))
	cache, err := os.OpenFile(index, os.O_WRONLY, 0600)
	if err != nil {
		t.Fatal(err)
	}
	var record [16]byte
	copy(record[:8], fake[:])
	binary.LittleEndian.PutUint64(record[8:], 1)
	_, err = cache.WriteAt(record[:], blockSlot(fake[:]))
	cache.Close()
	if err != nil {
		t.Fatal(err)
	}
	f.call(t, deltaRequest(1, "reuse", 3, "xyz"), 204)
	if f.store.total != 3 {
		t.Fatal("unverified block accepted")
	}
	f.call(t, deltaRequest(1, "chunk", 3, "xyz"), 200)
	f.call(t, req(1, "reuse", 6, ""), 400)
	for _, key := range []string{"Offset", "Length", "Chunk-SHA256"} {
		r := deltaRequest(1, "reuse", 6, "xyz")
		r.Header.Add("X-Space-"+key, r.Header.Get("X-Space-"+key))
		f.call(t, r, 400)
	}
	r := deltaRequest(1, "reuse", 6, "xyz")
	r.Header.Set("X-Space-Length", strconv.Itoa(maxChunk+1))
	f.call(t, r, 400)
	r = deltaRequest(1, "reuse", 6, "xyz")
	r.Header.Set("X-Space-Chunk-SHA256", "bad")
	f.call(t, r, 400)
	f.call(t, req(1, "reuse", 6, "a"), 400)
}

func TestDeltaZeroBlocks(t *testing.T) {
	f := createFixture(t)
	zero := strings.Repeat("\x00", 128<<10)
	f.call(t, req(1, "start", len(zero)*2, ""), 200)
	part := f.store.file(fmt.Sprintf("%048x", 1), ".part")
	if err := os.WriteFile(part, bytes.Repeat([]byte{1}, len(zero)*2), 0600); err != nil {
		t.Fatal(err)
	}
	f.call(t, deltaRequest(1, "chunk", 0, zero), 200)
	f.call(t, deltaRequest(1, "reuse", len(zero), zero), 200)
	b, err := os.ReadFile(part)
	if err != nil || len(b) != 2*len(zero) || string(b) != zero+zero || f.store.total != int64(len(b)) {
		t.Fatal("sparse upload exposed uncommitted bytes or lost quota")
	}
}
