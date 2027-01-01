package main

import (
	"net/http/httptest"
	"strings"
	"testing"
)

func TestLanding(t *testing.T) {
	for _, tc := range []struct{ path, accept, to string }{
		{"/", "text/html,application/xhtml+xml", "/space/landing.html"},
		{"/", "*/*", "/space/"},
		{"/space", "text/html", "/space/"},
		{"/web/client/login", "text/html", "/space/"},
	} {
		r := httptest.NewRequest("GET", tc.path, nil)
		r.Header.Set("Accept", tc.accept)
		w := httptest.NewRecorder()
		static(w, r)
		if w.Code != 302 || w.Header().Get("Location") != tc.to {
			t.Fatalf("%s redirect to %s", tc.path, w.Header().Get("Location"))
		}
	}
	files := map[string]string{"": "text/html", "landing.html": "text/html", "landing.js": "application/javascript", "landing.css": "text/css", "landing-silk.svg": "image/svg+xml", "orbit.svg": "image/svg+xml", "latin.woff2": "font/woff2", "cyrillic.woff2": "font/woff2"}
	for _, lang := range []string{"en", "ru"} {
		for _, view := range []string{"tray", "files", "backup", "welcome", "mobile-files", "mobile-backup"} {
			files["view-"+view+"-"+lang+".png"] = "image/png"
		}
	}
	for name, mime := range files {
		for _, method := range []string{"GET", "HEAD"} {
			w := httptest.NewRecorder()
			secure(w)
			static(w, httptest.NewRequest(method, "/space/"+name, nil))
			if w.Code != 200 || !strings.HasPrefix(w.Header().Get("Content-Type"), mime) || w.Header().Get("Content-Length") == "" || (w.Body.Len() == 0) != (method == "HEAD") {
				t.Errorf("%s %q missing or invalid content", method, name)
			}
			if method == "GET" && name == "" && strings.Contains(w.Body.String(), "landing.js") {
				t.Fatal("drive replaced with landing")
			}
		}
	}
}
