package main

import (
	"encoding/json"
	"image/png"
	"net/http/httptest"
	"strings"
	"testing"
)

func TestHomeScreenManifest(t *testing.T) {
	_, h := updateFixture(t)
	get := func(p string) *httptest.ResponseRecorder {
		t.Helper()
		return releaseRequest(t, h, httptest.NewRequest("GET", p, nil), 200)
	}
	page := get("/space/")
	if !strings.Contains(page.Header().Get("Content-Security-Policy"), "manifest-src 'self'") ||
		!strings.Contains(page.Body.String(), `rel="manifest" href="/space/space.webmanifest"`) ||
		!strings.Contains(page.Body.String(), `rel="apple-touch-icon" sizes="180x180" href="/space/space-180.png"`) {
		t.Fatal("missing install metadata")
	}
	m := get("/space/space.webmanifest")
	if m.Header().Get("Content-Type") != "application/manifest+json" {
		t.Fatal(m.Header())
	}
	var manifest struct {
		ID, Scope, Display string
		Start              string `json:"start_url"`
		Icons              []struct{ Src, Sizes, Type, Purpose string }
	}
	if e := json.Unmarshal(m.Body.Bytes(), &manifest); e != nil {
		t.Fatal(e)
	}
	if manifest.ID != "/space/" || manifest.Start != "/space/" || manifest.Scope != "/space/" || manifest.Display != "standalone" {
		t.Fatal("unexpected launch target", manifest)
	}
	icons := map[string]int{"/space/space-180.png": 180}
	for _, i := range manifest.Icons {
		size := map[string]int{"192x192": 192, "512x512": 512}[i.Sizes]
		if size == 0 || i.Type != "image/png" || !strings.HasPrefix(i.Src, "/space/") {
			t.Fatal(i)
		}
		icons[i.Src] = size
	}
	if icons["/space/space-192.png"] != 192 || icons["/space/space-512.png"] != 512 {
		t.Fatal("missing icons")
	}
	for p, size := range icons {
		img := get(p)
		cfg, e := png.DecodeConfig(img.Body)
		if e != nil || img.Header().Get("Content-Type") != "image/png" || cfg.Width != size || cfg.Height != size {
			t.Fatal(p, cfg, e)
		}
	}
}
