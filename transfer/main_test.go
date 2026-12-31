package transfer

import (
	"encoding/base64"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

const target = "/Общая/Тест + 100% #.txt"

func setup(t *testing.T, idle time.Duration, handler http.HandlerFunc) (*gateway, string) {
	upstream := httptest.NewServer(handler)
	g := newGateway(upstream.URL)
	g.chunkSize = 4
	g.idle = idle
	front := httptest.NewServer(g)
	t.Cleanup(func() {
		front.Close()
		g.mu.Lock()
		for _, s := range g.sessions {
			s.cancel()
		}
		g.mu.Unlock()
		upstream.Close()
	})
	return g, front.URL
}

func post(t *testing.T, host, method, user, id string, offset int, body string, want int) string {
	t.Helper()
	req, err := http.NewRequest("POST", host+prefix+method, strings.NewReader(body))
	if err != nil {
		t.Error(err)
		return ""
	}
	req.SetBasicAuth(user, "test")
	req.Header.Set("X-Space-Session", id)
	req.Header.Set("X-Space-Offset", strconv.Itoa(offset))
	req.Header.Set("X-Space-Path", base64.RawURLEncoding.EncodeToString([]byte(target)))
	req.Header.Set("X-Space-Size", "7")
	res, err := (&http.Client{Timeout: 4 * time.Second}).Do(req)
	if err != nil {
		t.Error(err)
		return ""
	}
	defer res.Body.Close()
	data, _ := io.ReadAll(res.Body)
	if res.StatusCode != want || res.Header.Get("X-Space-Upload") != "1" {
		t.Errorf("%s offset %d: got HTTP %d want %d", method, offset, res.StatusCode, want)
	}
	return string(data)
}

func TestStreamAndCommit(t *testing.T) {
	for _, code := range []int{201, 507} {
		t.Run(strconv.Itoa(code), func(t *testing.T) {
			t.Parallel()
			received := make(chan struct{}, 1)
			release := make(chan struct{})
			var puts atomic.Int32
			_, host := setup(t, time.Minute, func(w http.ResponseWriter, r *http.Request) {
				u, p, _ := r.BasicAuth()
				if u != "owner" || p != "test" {
					t.Error("wrong credentials")
				}
				switch r.Method {
				case "PROPFIND":
					if r.URL.Path != "/Общая/" || r.Header.Get("Depth") != "0" {
						t.Error("wrong parent")
					}
					w.WriteHeader(207)
				case "PUT":
					puts.Add(1)
					if r.URL.Path != target || r.ContentLength != 7 {
						t.Error("wrong PUT metadata")
					}
					data, err := io.ReadAll(r.Body)
					if err != nil || string(data) != "abcdefg" {
						t.Errorf("stream mismatch %q %v", data, err)
					}
					received <- struct{}{}
					select {
					case <-release:
					case <-time.After(2 * time.Second):
						t.Error("commit timeout")
					}
					w.WriteHeader(code)
				default:
					t.Error("unexpected method")
				}
			})
			id := post(t, host, "start", "owner", "", 0, "", 201)
			if len(id) != 48 {
				t.Fatal("missing id")
			}
			post(t, host, "chunk", "other", id, 0, "abcd", 404)
			post(t, host, "cancel", "other", id, 0, "", 404)
			post(t, host, "chunk", "owner", id, 1, "abcd", 409)
			post(t, host, "chunk", "owner", id, 0, "abc", 400)
			post(t, host, "chunk", "owner", id, 0, "abcd", 204)
			post(t, host, "chunk", "owner", id, 0, "abcd", 409)
			want := code
			if code == 201 {
				want = 204
			}
			end := make(chan struct{})
			go func() { post(t, host, "chunk", "owner", id, 4, "efg", want); close(end) }()
			select {
			case <-received:
				post(t, host, "chunk", "owner", id, 4, "efg", 409)
				select {
				case <-end:
					t.Error("acknowledged before upstream committed")
				default:
				}
			case <-time.After(2 * time.Second):
				t.Error("missing PUT")
			}
			close(release)
			<-end
			if puts.Load() != 1 {
				t.Error("not a single PUT")
			}
		})
	}
}

func TestConcurrentUploads(t *testing.T) {
	var completed atomic.Int32
	_, host := setup(t, time.Minute, func(w http.ResponseWriter, r *http.Request) {
		if r.Method == "PROPFIND" {
			w.WriteHeader(207)
			return
		}
		u, _, _ := r.BasicAuth()
		data, err := io.ReadAll(r.Body)
		if err != nil || string(data) != u+"123456" {
			t.Errorf("mixed sessions: %v", err)
		}
		completed.Add(1)
		w.WriteHeader(204)
	})
	var wg sync.WaitGroup
	for i := 0; i < 10; i++ {
		wg.Add(1)
		go func(user string) {
			defer wg.Done()
			id := post(t, host, "start", user, "", 0, "", 201)
			post(t, host, "chunk", user, id, 0, user+"123", 204)
			post(t, host, "chunk", user, id, 4, "456", 204)
		}(fmt.Sprint(i))
	}
	wg.Wait()
	if completed.Load() != 10 {
		t.Fatal("missing upload")
	}
}

func TestCancellationAndExpiry(t *testing.T) {
	interrupted := make(chan bool, 3)
	g, host := setup(t, 400*time.Millisecond, func(w http.ResponseWriter, r *http.Request) {
		user, _, _ := r.BasicAuth()
		if user == "denied" {
			w.WriteHeader(403)
			return
		}
		if r.Method == "PROPFIND" {
			w.WriteHeader(207)
			return
		}
		_, err := io.Copy(io.Discard, r.Body)
		interrupted <- err != nil
	})
	post(t, host, "start", "denied", "", 0, "", 403)
	ids := make([]string, 3)
	for i := range ids {
		ids[i] = post(t, host, "start", "tester", "", 0, "", 201)
		post(t, host, "chunk", "tester", ids[i], 0, "abcd", 204)
	}
	post(t, host, "start", "tester", "", 0, "", 429)
	post(t, host, "cancel", "tester", ids[0], 0, "", 204)
	for range ids {
		select {
		case partial := <-interrupted:
			if !partial {
				t.Error("incomplete body reported success")
			}
		case <-time.After(3 * time.Second):
			t.Fatal("did not abort upstream")
		}
	}
	for _, id := range ids {
		post(t, host, "chunk", "tester", id, 4, "efg", 404)
	}
	g.mu.Lock()
	defer g.mu.Unlock()
	if len(g.sessions) != 0 {
		t.Fatal("session leak")
	}
}

func TestPath(t *testing.T) {
	for _, p := range []string{"", "relative", "/", "/x/..", "/a/../b", "//foo", "/a\\b", "/\n"} {
		if validPath(p) {
			t.Errorf("accepted %q", p)
		}
	}
}
