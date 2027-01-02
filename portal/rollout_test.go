package main

import (
	"crypto/rand"
	"crypto/rsa"
	"fmt"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"testing"
)

func TestPublisherWaves(t *testing.T) {
	dir, h := updateFixture(t)
	data := []byte("fixture for rollout")
	if err := os.WriteFile(filepath.Join(dir, "Space.exe"), data, 0600); err != nil {
		t.Fatal(err)
	}
	key, err := rsa.GenerateKey(rand.Reader, 2048)
	if err != nil {
		t.Fatal(err)
	}
	m := putTestManifest(t, dir, "1.0.0", data, key)
	probe := func(group string, wait bool, code int) {
		t.Helper()
		r := httptest.NewRequest(http.MethodGet, "/_space/api/update", nil)
		if group != "" {
			r.Header.Set("X-Space-Update-Group", group)
		}
		w := releaseRequest(t, h, r, code)
		if (w.Header().Get("X-Space-Rollout") == "wait") != wait || w.Header().Get("Cache-Control") != "private, no-store" {
			t.Fatalf("group %s: %v", group, w.Header())
		}
	}
	set := func(percent int) {
		t.Helper()
		if err := os.WriteFile(rolloutPath(), []byte(fmt.Sprintf(`{"version":"1.0.0","percent":%d,"stopOnRollback":true}`, percent)), 0600); err != nil {
			t.Fatal(err)
		}
	}
	probe("", false, 200)
	set(0)
	probe("pilot", false, 200)
	probe("0", true, 200)
	probe("", false, 503)
	set(25)
	probe("24", false, 200)
	probe("25", true, 200)
	probe("-1", true, 200)
	probe("", false, 503)
	set(101)
	probe("pilot", true, 200)
	set(100)
	probe("99", false, 200)
	probe("", false, 200)
	report := http.Header{}
	report.Set("X-Space-Update-Version", m.Version)
	report.Set("X-Space-Update-Rejected", m.Version)
	report.Set("X-Space-Device", "00001111222233334444555566667777")
	recordRollback(report)
	probe("pilot", false, 200)
	report.Set("X-Space-Mounted", "1")
	req := httptest.NewRequest(http.MethodGet, "/_space/api/update", nil)
	req.Header = report
	releaseRequest(t, h, req, 200)
	probe("pilot", false, 200)
	recordRollback(report)
	probe("pilot", true, 200)
	probe("", false, 503)
	if err := os.Remove(rolloutPath()); err != nil {
		t.Fatal(err)
	}
	probe("", false, 200)
}
