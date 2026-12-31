package main

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"html"
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"path"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

// Avoid t.Parallel here: the portal uses process-wide origins and policy cache.
// The fixtures need neither an admin login nor a real SFTPGo instance.
func fileServer(t *testing.T, fn http.HandlerFunc) {
	t.Helper()
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if strings.HasPrefix(r.URL.Path, "/api/v2/user/") && r.URL.Path != "/api/v2/user/token" {
			if r.Header.Get("Authorization") != "Bearer fixture-token" {
				t.Error("wrong user token")
				w.WriteHeader(401)
				return
			}
		} else if u, p, ok := r.BasicAuth(); !ok || u != "fixture" || p != "test" {
			t.Error("missing DAV credentials")
			w.WriteHeader(401)
			return
		}
		if r.Header.Get("Cookie") != "" {
			t.Error("portal cookie leaked to storage")
		}
		fn(w, r)
	}))
	oldDAV, oldAPI := davOrigin, apiOrigin
	davOrigin, apiOrigin = srv.URL, srv.URL+"/api/v2"
	t.Cleanup(func() { srv.Close(); davOrigin, apiOrigin = oldDAV, oldAPI })
}

// Unit tests for DAV serialization use a direct writer. history_test.go
// exercises the production boundary including the snapshot transaction.
func directFileOperation(w http.ResponseWriter, r *http.Request, op string, c credentials, d map[string]any) error {
	return fileOperations(w, r, op, c, d, func(_ *http.Request, _ credentials, _, _, _ string, _ int64, apply func() error) error {
		return apply()
	})
}

func fileCall(t *testing.T, method, op, p string, data map[string]any, body []byte, expected int) *httptest.ResponseRecorder {
	t.Helper()
	r := httptest.NewRequest(method, "/_space/api/"+op+"?path="+url.QueryEscape(p), bytes.NewReader(body))
	r.Header.Set("Cookie", "portal=dummy")
	if method == "POST" {
		if data == nil {
			data = map[string]any{}
		}
		data["path"] = p
	}
	w := httptest.NewRecorder()
	e := directFileOperation(w, r, op, credentials{u: "fixture", p: "test"}, data)
	if e != nil {
		if pe, ok := e.(problem); !ok || pe.code != expected {
			t.Fatalf("%s %q: error %v, expected %d", op, p, e, expected)
		}
	} else if w.Code != expected {
		t.Fatalf("%s %q: status %d, expected %d", op, p, w.Code, expected)
	}
	return w
}

func fileXML(p string, dir bool) string {
	href := (&url.URL{Path: p}).EscapedPath()
	resource := ""
	if dir {
		resource = "<D:collection/>"
		href += "/"
	}
	return fmt.Sprintf("<D:response><D:href>%s</D:href><D:propstat><D:prop><D:resourcetype>%s</D:resourcetype><D:getcontentlength>4294967299</D:getcontentlength><D:getlastmodified>Thu, 01 Jan 1970 00:01:00 GMT</D:getlastmodified></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>", html.EscapeString(href), resource)
}

func fileMulti(w http.ResponseWriter, items ...string) {
	w.Header().Set("Content-Type", "application/xml")
	w.WriteHeader(207)
	fmt.Fprint(w, "<D:multistatus xmlns:D=\"DAV:\">", strings.Join(items, ""), "</D:multistatus>")
}

func TestFilesListing(t *testing.T) {
	const name = "Фото #1 + 100% & ещё.png"
	fileServer(t, func(w http.ResponseWriter, r *http.Request) {
		if r.Method != "PROPFIND" || r.URL.Path != "/Общая" || r.Header.Get("Depth") != "1" {
			t.Errorf("unexpected PROPFIND: %s %s", r.Method, r.URL)
		}
		fileMulti(w, fileXML("/Общая/"+name, false), fileXML("/Общая", true), fileXML("/Общая/Папка", true),
			fileXML("/Другая/Невидимый", false), fileXML("/Общая/Папка/Глубже", false))
	})
	w := fileCall(t, "GET", "files", "/Общая", nil, nil, 200)
	var list struct{ Items []fileItem }
	if e := json.Unmarshal(w.Body.Bytes(), &list); e != nil {
		t.Fatal(e)
	}
	if len(list.Items) != 2 || !list.Items[0].Dir || list.Items[0].Name != "Папка" ||
		list.Items[1] != (fileItem{Name: name, Size: 4294967299, Modified: 60000}) {
		t.Fatalf("invalid listing: %#v", list.Items)
	}
}

func TestFilesPreviewAndDownload(t *testing.T) {
	png := append([]byte("\x89PNG\r\n\x1a\n"), bytes.Repeat([]byte{9}, 512<<10)...)
	fileServer(t, func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/Общая/А + #% .png":
			w.Write(png)
		case "/Общая/bad.png":
			w.Header().Set("Content-Type", "image/png")
			io.WriteString(w, "<svg></svg>")
		default:
			t.Error("wrong path")
			w.WriteHeader(404)
		}
	})
	for _, op := range []string{"download", "preview"} {
		w := fileCall(t, "GET", op, "/Общая/А + #% .png", nil, nil, 200)
		typ, mode := "image/png", "inline"
		if op == "download" {
			typ, mode = "application/octet-stream", "attachment"
		}
		disposition := w.Header().Get("Content-Disposition")
		if !bytes.Equal(w.Body.Bytes(), png) || w.Header().Get("Content-Type") != typ ||
			!strings.HasPrefix(disposition, mode+"; filename*=UTF-8''") || !strings.Contains(disposition, "%20%2B%20%23%25%20.png") {
			t.Errorf("wrong %s bytes or headers: %v", op, w.Header())
		}
	}
	fileCall(t, "GET", "preview", "/Общая/bad.png", nil, nil, 400)
}

func TestFilesUploadCreateOnly(t *testing.T) {
	const dest = "/Общая/файл #.bin"
	for _, tc := range []struct {
		name         string
		size, status int
	}{
		{"empty", 0, 200}, {"stream", 2 << 20, 200}, {"exists", 1, 412}, {"concurrent collision", 1, 412},
	} {
		t.Run(tc.name, func(t *testing.T) {
			body := bytes.Repeat([]byte("X"), tc.size)
			var put, move, del atomic.Int32
			fileServer(t, func(w http.ResponseWriter, r *http.Request) {
				if r.Method == "PROPFIND" {
					if r.Header.Get("Depth") != "0" || r.URL.Path != dest {
						t.Error("wrong preflight")
					}
					if tc.name == "exists" {
						fileMulti(w, fileXML(dest, false))
					} else {
						w.WriteHeader(404)
					}
					return
				}
				if path.Dir(r.URL.Path) != "/Общая" || !strings.HasSuffix(r.URL.Path, ".part") {
					t.Error("expected temporary sibling")
				}
				switch r.Method {
				case "PUT":
					put.Add(1)
					b, e := io.ReadAll(r.Body)
					if e != nil || !bytes.Equal(b, body) || r.ContentLength != int64(len(body)) || r.Header.Get("If-None-Match") != "*" {
						t.Error("wrong PUT content")
					}
					w.WriteHeader(201)
				case "MOVE":
					move.Add(1)
					u, e := url.Parse(r.Header.Get("Destination"))
					if e != nil || u.Host != r.Host || u.Path != dest || r.Header.Get("Overwrite") != "F" {
						t.Error("bad move destination or overwrite flag")
					}
					if tc.name == "concurrent collision" {
						w.WriteHeader(412)
					} else {
						w.WriteHeader(201)
					}
				case "DELETE":
					del.Add(1)
					w.WriteHeader(204)
				default:
					t.Errorf("unexpected %s", r.Method)
				}
			})
			fileCall(t, "PUT", "upload", dest, nil, body, tc.status)
			expected, cleanup := int32(1), int32(0)
			if tc.name == "exists" {
				expected = 0
			}
			if tc.name == "concurrent collision" {
				cleanup = 1
			}
			if put.Load() != expected || move.Load() != expected || del.Load() != cleanup {
				t.Error("wrong number of writes or incomplete cleanup")
			}
		})
	}
}

func TestFilesGuardsAndUpstreamErrors(t *testing.T) {
	fileServer(t, func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/Общая/redirect":
			w.Header().Set("Location", "/do-not-follow")
			w.WriteHeader(302)
		case "/Общая/full":
			w.WriteHeader(507)
		case "/Общая/locked":
			w.WriteHeader(423)
		case "/Общая/partial":
			w.WriteHeader(207)
		default:
			t.Errorf("unexpected request %s %s", r.Method, r.URL)
			w.WriteHeader(403)
		}
	})
	for _, p := range []string{"/", "/Общая", "/Общая/../file", "//host/path", "/Общая/./file", "/Общая/a\\b", "/Общая/\n"} {
		fileCall(t, "POST", "delete", p, nil, nil, 400)
	}
	for _, to := range []string{"/", "/name", "/Общая/b", "/Общая/b/sub"} {
		fileCall(t, "POST", "move", "/Общая/b", map[string]any{"to": to}, nil, 400)
	}
	fileCall(t, "GET", "delete", "/Общая/a", nil, nil, 404)
	fileCall(t, "POST", "mkdir", "/Общая/full", nil, nil, 507)
	fileCall(t, "POST", "delete", "/Общая/locked", nil, nil, 423)
	fileCall(t, "POST", "delete", "/Общая/partial", nil, nil, 502)
	fileCall(t, "GET", "download", "/Общая/redirect", nil, nil, 502)
}

func TestFilesCancelledUploadRemovesTemporaryFile(t *testing.T) {
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	var removed atomic.Bool
	fileServer(t, func(w http.ResponseWriter, r *http.Request) {
		switch r.Method {
		case "PROPFIND":
			w.WriteHeader(404)
		case "PUT":
			io.Copy(io.Discard, r.Body)
			w.WriteHeader(201)
		case "MOVE":
			// The caller disconnects after PUT, before MOVE can succeed.
			cancel()
			w.WriteHeader(409)
		case "DELETE":
			removed.Store(strings.HasSuffix(r.URL.Path, ".part"))
			w.WriteHeader(204)
		}
	})
	r := httptest.NewRequestWithContext(ctx, "PUT", "/_space/api/upload?path=/folder/file", strings.NewReader("abc"))
	err := directFileOperation(httptest.NewRecorder(), r, "upload", credentials{u: "fixture", p: "test"}, nil)
	if err == nil || !removed.Load() {
		t.Fatal("cancellation must fail the upload and remove the temporary DAV file")
	}
}

func TestFilesShareLifecycle(t *testing.T) {
	rightsMu.Lock()
	original := policies
	policies = map[string]accountInfo{"fixture": {Owner: false, expiry: time.Now().Add(time.Hour)}}
	rightsMu.Unlock()
	t.Cleanup(func() { rightsMu.Lock(); policies = original; rightsMu.Unlock() })
	var tokenCount, logoutCount, created, revoked atomic.Int32
	fileServer(t, func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/api/v2/user/token":
			tokenCount.Add(1)
			io.WriteString(w, "{\"access_token\":\"fixture-token\"}")
		case "/api/v2/user/logout":
			logoutCount.Add(1)
			w.WriteHeader(200)
		case "/Общая", "/Общая/a.txt":
			fileMulti(w, fileXML(r.URL.Path, r.URL.Path == "/Общая"))
		case "/api/v2/user/shares":
			if r.Method == "POST" {
				created.Add(1)
				var input struct {
					Scope    int
					Password string
					Paths    []string
					Expires  int64 `json:"expires_at"`
				}
				err := json.NewDecoder(r.Body).Decode(&input)
				diff := time.Until(time.UnixMilli(input.Expires))
				if err != nil || input.Scope != 1 || input.Password != "link-test" || len(input.Paths) != 1 || diff < 47*time.Hour || diff > 49*time.Hour {
					t.Error("invalid share properties")
				}
				w.Header().Set("X-Object-ID", "abc123")
				w.WriteHeader(201)
			} else {
				io.WriteString(w, "[{\"id\":\"abc123\",\"name\":\"Shared\",\"scope\":1,\"description\":\"Space:folder\",\"paths\":[\"/A\"],\"used_tokens\":2},{\"id\":\"write-only\",\"scope\":2}]")
			}
		case "/api/v2/user/shares/abc123":
			if r.Method != "DELETE" {
				t.Error("unexpected share method")
			}
			revoked.Add(1)
			w.WriteHeader(200)
		default:
			t.Errorf("unexpected API path %s", r.URL)
			w.WriteHeader(404)
		}
	})
	fileCall(t, "GET", "shares", "", nil, nil, 403)
	if tokenCount.Load() != 0 {
		t.Fatal("non-owner could request a token")
	}
	rightsMu.Lock()
	policies["fixture"] = accountInfo{Owner: true, expiry: time.Now().Add(time.Hour)}
	rightsMu.Unlock()
	for _, p := range []string{"/Общая", "/Общая/a.txt"} {
		w := fileCall(t, "POST", "share", p, map[string]any{"days": float64(2), "password": "link-test"}, nil, 200)
		var out struct{ URL string }
		if err := json.Unmarshal(w.Body.Bytes(), &out); err != nil {
			t.Fatal(err)
		}
		if !strings.HasPrefix(out.URL, "/web/client/pubshares/abc123") ||
			(p == "/Общая") != strings.HasSuffix(out.URL, "/browse") || strings.Contains(w.Body.String(), "link-test") {
			t.Fatalf("unsafe or malformed result: %s", w.Body)
		}
	}
	w := fileCall(t, "GET", "shares", "", nil, nil, 200)
	if !strings.Contains(w.Body.String(), "\"used\":2") || strings.Contains(w.Body.String(), "write-only") {
		t.Fatalf("unexpected public links: %s", w.Body)
	}
	fileCall(t, "POST", "unshare", "", map[string]any{"id": "abc123"}, nil, 200)
	fileCall(t, "POST", "unshare", "", map[string]any{"id": "../admin"}, nil, 400)
	if revoked.Load() != 1 || created.Load() != 2 || tokenCount.Load() != logoutCount.Load() {
		t.Fatal("missing share operation or token cleanup")
	}
}
