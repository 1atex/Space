package transfer

import (
	"bytes"
	"crypto/sha256"
	"encoding/base64"
	"io"
	"math/rand/v2"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

// Opt in with SPACE_TRANSFER_TEST_MIB=10240. Storage peaks at two copies
// of the requested size plus the existing reserve. Nothing leaves loopback.
func TestV2LoopbackRecovery(t *testing.T) {
	raw := os.Getenv("SPACE_TRANSFER_TEST_MIB")
	if raw == "" {
		t.Skip("set SPACE_TRANSFER_TEST_MIB to run the disk-backed recovery test")
	}
	size, err := strconv.ParseInt(raw, 10, 64)
	if err != nil || size < 32 || size > 96*1024 {
		t.Fatal("expected 32..98304 MiB")
	}
	total := size << 20
	dir := t.TempDir()
	if free := available(dir); free < 2*total+reserve+(64<<20) {
		t.Fatalf("insufficient free space on the test volume: %d bytes", free)
	}
	const destination = "/shared/movie.bin"
	final := filepath.Join(dir, "movie.bin")
	stage := final + ".tmp"
	var published atomic.Int32
	dav := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		user, pw, ok := r.BasicAuth()
		if !ok || pw != "fixture" || user != "writer" && !(user == "reader" && r.Method == "GET") {
			w.WriteHeader(401)
			return
		}
		switch r.Method {
		case "PROPFIND":
			w.WriteHeader(207)
		case "GET", "HEAD":
			if r.URL.Path != destination {
				w.WriteHeader(404)
				return
			}
			http.ServeFile(w, r, final)
		case "PUT":
			if r.ContentLength != total || !strings.HasSuffix(r.URL.Path, ".part") {
				w.WriteHeader(400)
				return
			}
			f, err := os.OpenFile(stage, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
			if err != nil {
				w.WriteHeader(507)
				return
			}
			n, err := io.Copy(f, r.Body)
			if closeErr := f.Close(); err != nil || closeErr != nil || n != total {
				w.WriteHeader(507)
				return
			}
			w.WriteHeader(201)
		case "MOVE":
			if r.Header.Get("Destination") != "http://"+r.Host+destination || r.Header.Get("Overwrite") != "F" ||
				published.Load() != 0 || os.Rename(stage, final) != nil {
				w.WriteHeader(412)
				return
			}
			published.Add(1)
			w.WriteHeader(201)
		default:
			w.WriteHeader(405)
		}
	}))
	defer dav.Close()
	var gatewayServer *httptest.Server
	var ackLost atomic.Bool
	restart := func() {
		if gatewayServer != nil {
			gatewayServer.Close()
		}
		g := New(dav.URL, dir, nil)
		gatewayServer = httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			if r.Header.Get("X-Test-Lose-Reply") == "1" {
				// Drop the actual TCP connection after the gateway durably accepted the chunk.
				response := httptest.NewRecorder()
				g.ServeHTTP(response, r)
				ackLost.Store(response.Code == 200)
				panic(http.ErrAbortHandler)
			}
			g.ServeHTTP(w, r)
		}))
	}
	restart()
	defer func() { gatewayServer.Close() }()
	client := &http.Client{Timeout: 45 * time.Second}
	id := strings.Repeat("a", 48)
	call := func(action string, offset int64, data []byte, drop bool) int {
		t.Helper()
		r, err := http.NewRequestWithContext(t.Context(), "POST", gatewayServer.URL+prefix+"v2/"+action, bytes.NewReader(data))
		if err != nil {
			t.Fatal(err)
		}
		r.SetBasicAuth("writer", "fixture")
		r.Header.Set("X-Space-Session", id)
		r.Header.Set("X-Space-Path", base64.RawURLEncoding.EncodeToString([]byte(destination)))
		r.Header.Set("X-Space-Size", strconv.FormatInt(total, 10))
		r.Header.Set("X-Space-Offset", strconv.FormatInt(offset, 10))
		if drop {
			ackLost.Store(false)
			r.Header.Set("X-Test-Lose-Reply", "1")
		}
		resp, err := client.Do(r)
		if err != nil {
			if drop && ackLost.Load() {
				return 0
			}
			t.Fatal(err)
		}
		defer resp.Body.Close()
		if drop {
			t.Fatal("the test ACK reached the client")
		}
		if action == "finish" && (resp.StatusCode == 202 || resp.StatusCode == 204) {
			return resp.StatusCode
		}
		if resp.StatusCode != 200 || resp.Header.Get("X-Space-Offset") != strconv.FormatInt(offset+int64(len(data)), 10) {
			t.Fatalf("%s at %d: unexpected status %d, confirmed offset %s", action, offset, resp.StatusCode, resp.Header.Get("X-Space-Offset"))
		}
		return resp.StatusCode
	}
	get := func(want int) []byte {
		t.Helper()
		r, err := http.NewRequestWithContext(t.Context(), "GET", dav.URL+destination, nil)
		if err != nil {
			t.Fatal(err)
		}
		r.SetBasicAuth("reader", "fixture")
		resp, err := dav.Client().Do(r)
		if err != nil {
			t.Fatal(err)
		}
		defer resp.Body.Close()
		if resp.StatusCode != want {
			t.Fatalf("reader got %d, expected %d", resp.StatusCode, want)
		}
		if want == 404 {
			return nil
		}
		hash := sha256.New()
		n, err := io.Copy(hash, resp.Body)
		if err != nil || n != total {
			t.Fatalf("reader got %d bytes: %v", n, err)
		}
		return hash.Sum(nil)
	}
	started := time.Now()
	source := sha256.New()
	random := rand.NewChaCha8([32]byte{14})
	block := make([]byte, maxChunk)
	call("start", 0, nil, false)
	for offset := int64(0); offset < total; {
		part := block[:min(total-offset, maxChunk)]
		if _, err := io.ReadFull(random, part); err != nil {
			t.Fatal(err)
		}
		source.Write(part)
		end := offset + int64(len(part))
		lost := offset == 0 || offset < total/2 && end >= total/2 || end == total
		call("chunk", offset, part, lost)
		if lost {
			restart()
			call("status", end, nil, false)
			call("chunk", offset, part, false)
			get(404)
			t.Logf("lost response, restarted at %d, replay accepted once", end)
		}
		offset = end
	}
	uploaded := time.Since(started)
	for call("finish", total, nil, false) == 202 {
		time.Sleep(50 * time.Millisecond)
	}
	restart()
	if call("finish", total, nil, false) != 204 || published.Load() != 1 {
		t.Fatal("duplicate or missing publication")
	}
	received := get(200)
	if !bytes.Equal(source.Sum(nil), received) {
		t.Fatalf("SHA-256 mismatch: source %x, reader %x", source.Sum(nil), received)
	}
	t.Logf("%d MiB, upload including retries %v, end to end %v, SHA-256 %x", size, uploaded, time.Since(started), received)
}
