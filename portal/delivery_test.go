package main

import (
	"archive/zip"
	"bytes"
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"sync/atomic"
	"testing"
	"time"
)

func setupDelivery(t *testing.T, changed, removed *atomic.Bool) http.Handler {
	t.Helper()
	f := setupReady(t, nil)
	t.Setenv("SPACE_SPOOL", t.TempDir())
	t.Setenv("SPACE_DELIVERY_USER_BYTES", "10485760")
	t.Setenv("SPACE_DELIVERY_MAX_BYTES", "10485760")
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		u, p, ok := r.BasicAuth()
		if !ok || p != "test" {
			w.WriteHeader(401)
			return
		}
		if r.URL.Path == "/" && r.Method == "PROPFIND" {
			w.WriteHeader(207)
			return
		}
		if removed.Load() || u != "writer" {
			w.WriteHeader(404)
			return
		}
		switch r.Method {
		case "PROPFIND":
			if r.URL.Path == readyTestPath && r.Header.Get("Depth") == "1" {
				fileMulti(w, fileXML(readyTestPath, true), readyXML(readyTestPath+"/file.txt", `"v1"`), fileXML(readyTestPath+"/Empty", true))
			} else {
				fileMulti(w, fileXML(r.URL.Path, true))
			}
		case "HEAD", "GET":
			if r.URL.Path != readyTestPath+"/file.txt" || r.Method == "GET" && r.Header.Get("If-Match") != `"v1"` {
				w.WriteHeader(412)
				return
			}
			w.Header().Set("Content-Length", "3")
			w.Header().Set("ETag", `"v1"`)
			if r.Method == "GET" {
				io.WriteString(w, "abc")
			} else if changed.Load() {
				w.Header().Set("ETag", `"v2"`)
			}
		default:
			w.WriteHeader(405)
		}
	}))
	prev := deliveries
	deliveries = &deliveryStore{}
	davOrigin = srv.URL
	t.Cleanup(func() {
		deliveries.wg.Wait()
		if deliveries.db != nil {
			deliveries.db.Close()
		}
		deliveries = prev
		srv.Close()
	})
	return f
}
func deliveryGet(t *testing.T, f http.Handler, user, op, rng string, status int) *httptest.ResponseRecorder {
	t.Helper()
	req := httptest.NewRequest("GET", "https://"+domain+apiPrefix+op, nil)
	if user != "" {
		req.SetBasicAuth(user, "test")
	}
	if rng != "" {
		req.Header.Set("Range", rng)
	}
	w := httptest.NewRecorder()
	f.ServeHTTP(w, req)
	if w.Code != status {
		t.Fatalf("%s wanted %d got %d: %s", op, status, w.Code, w.Body.String())
	}
	return w
}
func createTestDelivery(t *testing.T, f http.Handler) string {
	t.Helper()
	raw := readyPost(t, f, "writer", "delivery-create", map[string]any{"path": readyTestPath, "members": []string{"reader", "owner"}, "days": 1}, 200)
	var v deliveryItem
	if err := json.Unmarshal([]byte(raw), &v); err != nil || !digestPattern.MatchString(v.ID) {
		t.Fatal(raw)
	}
	deliveries.wg.Wait()
	return v.ID
}
func testDeliveryList(t *testing.T, f http.Handler, user string) []deliveryItem {
	t.Helper()
	w := deliveryGet(t, f, user, "deliveries", "", 200)
	var v struct{ Items []deliveryItem }
	if err := json.Unmarshal(w.Body.Bytes(), &v); err != nil {
		t.Fatal(err)
	}
	return v.Items
}
func TestDeliverySnapshotAndReceipts(t *testing.T) {
	var changed, removed atomic.Bool
	f := setupDelivery(t, &changed, &removed)
	body := map[string]any{"path": readyTestPath, "members": []string{"owner"}, "days": 7}
	readyPost(t, f, "reader", "delivery-create", body, 403)
	body["members"] = []string{"owner", "outsider"}
	readyPost(t, f, "writer", "delivery-create", body, 403)
	body["members"] = []string{"reader", "reader"}
	readyPost(t, f, "writer", "delivery-create", body, 400)
	id := createTestDelivery(t, f)
	removed.Store(true)
	sender := testDeliveryList(t, f, "writer")
	if len(sender) != 1 || len(sender[0].Recipients) != 2 || sender[0].Status != "ready" || sender[0].Files != 1 {
		t.Fatalf("bad snapshot: %+v", sender)
	}
	item := sender[0]
	if list := testDeliveryList(t, f, "outsider"); len(list) != 0 {
		t.Fatal(list)
	}
	if list := testDeliveryList(t, f, "reader"); len(list) != 1 || len(list[0].Recipients) != 1 || list[0].Recipients[0].Username != "reader" {
		t.Fatal(list)
	}
	body = map[string]any{"id": id}
	download := "delivery-download?id=" + id
	deliveryGet(t, f, "", download, "", 401)
	deliveryGet(t, f, "outsider", download, "", 403)
	deliveryGet(t, f, "reader", download, "bytes=1-2,3-4", 400)
	deliveryGet(t, f, "reader", download, "bytes=900000-", 416)
	manifest := deliveryGet(t, f, "reader", "delivery-manifest?id="+id, "", 200)
	var m deliveryManifest
	if err := json.Unmarshal(manifest.Body.Bytes(), &m); err != nil || len(m.Files) != 1 || len(m.Dirs) != 1 || m.Files[0].Path != "file.txt" || m.Files[0].SHA256 != fmt.Sprintf("%x", sha256.Sum256([]byte("abc"))) {
		t.Fatal(manifest.Body.String())
	}
	for i := 0; i < 2; i++ {
		deliveryGet(t, f, "reader", download, "bytes=8-", 206)
	}
	before := testDeliveryList(t, f, "reader")[0].Recipients[0]
	if before.Downloaded != 0 || before.Transferred != item.Size-8 {
		t.Fatal(before)
	}
	readyPost(t, f, "reader", "delivery-confirm", body, 409)
	if err := deliveries.db.Close(); err != nil {
		t.Fatal(err)
	}
	deliveries = &deliveryStore{}
	deliveryGet(t, f, "reader", download, "bytes=0-10", 206)
	readyPost(t, f, "reader", "delivery-confirm", body, 200)
	after := testDeliveryList(t, f, "writer")[0].Recipients
	if after[0].Downloaded != 0 || after[1].Confirmed == 0 || after[1].Downloaded == 0 || after[1].Transferred != item.Size {
		t.Fatal(after)
	}
	full := deliveryGet(t, f, "owner", download, "", 200)
	if int64(full.Body.Len()) != item.Size || fmt.Sprintf("%x", sha256.Sum256(full.Body.Bytes())) != item.SHA256 {
		t.Fatal(item)
	}
	z, err := zip.NewReader(bytes.NewReader(full.Body.Bytes()), item.Size)
	if err != nil || len(z.File) != 2 || z.File[0].Name != "Empty/" {
		t.Fatal(err)
	}
	file, err := z.Open("file.txt")
	if err != nil {
		t.Fatal(err)
	}
	data, err := io.ReadAll(file)
	file.Close()
	if err != nil || string(data) != "abc" {
		t.Fatal(err, string(data))
	}
	readyPost(t, f, "reader", "delivery-revoke", body, 403)
	readyTestACL(t, false)
	deliveryGet(t, f, "reader", download, "", 403)
	if len(testDeliveryList(t, f, "reader")) != 0 {
		t.Fatal("removed member can still list deliveries")
	}
	readyTestACL(t, true)
	deliveryGet(t, f, "reader", download, "", 403)
	if !testDeliveryList(t, f, "writer")[0].Recipients[1].Revoked {
		t.Fatal("old grant was reused")
	}
	readyPost(t, f, "writer", "delivery-revoke", body, 200)
	deliveryGet(t, f, "owner", download, "", 410)
	if _, err = os.Stat(deliveries.file(id, ".zip")); !os.IsNotExist(err) {
		t.Fatal("snapshot retained after revoke")
	}
}

func TestDeliveryFailureAndExpiry(t *testing.T) {
	var changed, removed atomic.Bool
	f := setupDelivery(t, &changed, &removed)
	changed.Store(true)
	first := createTestDelivery(t, f)
	changed.Store(false)
	deliveries.budget = 1
	second := createTestDelivery(t, f)
	for _, id := range []string{first, second} {
		v, err := deliveries.lookup("writer", id)
		if err != nil || v.Status != "failed" {
			t.Fatal(v, err)
		}
		deliveryGet(t, f, "reader", "delivery-download?id="+id, "", 410)
		for _, ext := range []string{".zip", ".json", ".part"} {
			if _, err = os.Stat(deliveries.file(id, ext)); !os.IsNotExist(err) {
				t.Fatal("incomplete snapshot retained", ext)
			}
		}
	}
	deliveries.budget = 1 << 20
	id := createTestDelivery(t, f)
	if err := deliveries.cleanup(time.Now().Add(25 * time.Hour)); err != nil {
		t.Fatal(err)
	}
	v, err := deliveries.lookup("writer", id)
	if err != nil || v.Status != "expired" {
		t.Fatal(v, err)
	}
	deliveryGet(t, f, "reader", "delivery-download?id="+id, "", 410)
	if _, err = os.Stat(deliveries.file(id, ".zip")); !os.IsNotExist(err) {
		t.Fatal("expired snapshot retained")
	}
	if err = deliveries.cleanup(time.Now().Add(49 * time.Hour)); err != nil {
		t.Fatal(err)
	}
	if list := testDeliveryList(t, f, "writer"); len(list) != 0 {
		t.Fatal(list)
	}
}

func TestDeliveryInterruptedBuildAndStream(t *testing.T) {
	var changed, removed atomic.Bool
	f := setupDelivery(t, &changed, &removed)
	id := createTestDelivery(t, f)
	v, err := deliveries.lookup("reader", id)
	if err != nil {
		t.Fatal(err)
	}
	output := &deliveryWriter{ResponseWriter: httptest.NewRecorder(), store: deliveries, item: v, user: "reader"}
	output.WriteHeader(http.StatusOK)
	if n, err := output.Write([]byte("a")); n != 1 || err != nil {
		t.Fatal(n, err)
	}
	readyTestACL(t, false)
	readyTestACL(t, true)
	output.last = time.Time{}
	if n, err := output.Write([]byte("b")); n != 0 || err == nil {
		t.Fatal("continued after withdrawal", n, err)
	}

	tmp := deliveries.file(id, ".part")
	if err = os.Rename(deliveries.file(id, ".zip"), tmp); err != nil {
		t.Fatal(err)
	}
	if _, err = deliveries.db.Exec("UPDATE packages SET status='preparing' WHERE id=?", id); err != nil {
		t.Fatal(err)
	}
	if err = deliveries.db.Close(); err != nil {
		t.Fatal(err)
	}
	deliveries = &deliveryStore{}
	if err = deliveries.cleanup(time.Now()); err != nil {
		t.Fatal(err)
	}
	if _, err = os.Stat(tmp); !os.IsNotExist(err) {
		t.Fatal("partial ZIP survived startup cleanup")
	}
	if v, err = deliveries.lookup("writer", id); err != nil || v.Status != "failed" {
		t.Fatal(v, err)
	}
}
