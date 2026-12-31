package main

import (
	"archive/zip"
	"bytes"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
)

func TestWebZip(t *testing.T) {
	fileServer(t, func(w http.ResponseWriter, r *http.Request) {
		switch r.Method + " " + r.URL.Path {
		case "PROPFIND /Docs":
			fileMulti(w, fileXML("/Docs", true), fileXML("/Docs/Фото", true), strings.ReplaceAll(fileXML("/Docs/file.txt", false), "4294967299", "3"), fileXML("/Docs/private", true))
		case "PROPFIND /Docs/Фото":
			fileMulti(w, fileXML("/Docs/Фото", true), fileXML("/Docs/Фото/empty", true))
		case "PROPFIND /Docs/Фото/empty":
			fileMulti(w, fileXML("/Docs/Фото/empty", true))
		case "GET /Docs/file.txt":
			io.WriteString(w, "abc")
		default:
			t.Error(r.Method, r.URL.Path)
			w.WriteHeader(403)
		}
	})
	for _, test := range []struct {
		q      string
		status int
	}{
		{"", 400}, {"&name=..", 400}, {"&name=a%2Fb", 400}, {"&name=a%5Cb", 400}, {"&name=x&name=x", 400}, {"&name=unknown", 404}, {"&name=file.txt&name=Фото", 200},
	} {
		r := httptest.NewRequest("GET", "/?path=/Docs"+test.q, nil)
		w := httptest.NewRecorder()
		err := files(w, r, "zip", credentials{u: "fixture", p: "test"}, nil)
		if test.status != 200 {
			if p, ok := err.(problem); !ok || p.code != test.status {
				t.Errorf("%s: %v", test.q, err)
			}
			continue
		}
		if err != nil {
			t.Fatal(err)
		}
		z, e := zip.NewReader(bytes.NewReader(w.Body.Bytes()), int64(w.Body.Len()))
		if e != nil {
			t.Fatal(e)
		}
		if len(z.File) != 3 || z.File[0].Name != "Фото/" || z.File[1].Name != "Фото/empty/" || z.File[2].Name != "file.txt" {
			t.Fatal("unexpected zip tree")
		}
		f, e := z.File[2].Open()
		if e != nil {
			t.Fatal(e)
		}
		b, e := io.ReadAll(f)
		f.Close()
		if e != nil || string(b) != "abc" {
			t.Fatal(e, string(b))
		}
	}
}
func TestWebCopy(t *testing.T) {
	fileServer(t, func(w http.ResponseWriter, r *http.Request) {
		if r.Method != "COPY" || r.URL.Path != "/A/file" || r.Header.Get("Overwrite") != "F" || r.Header.Get("Destination") != davURL("/B/file") {
			t.Error("wrong copy", r.Method, r.URL.Path)
		}
		w.WriteHeader(201)
	})
	for _, to := range []string{"/Root", "/A/file/nested", "/A/file", "/B/../C"} {
		fileOp15(t, to, 400)
	}
	fileOp15(t, "/B/file", 200)
}
func fileOp15(t *testing.T, to string, code int) {
	t.Helper()
	r := httptest.NewRequest("POST", "/", nil)
	w := httptest.NewRecorder()
	e := directFileOperation(w, r, "copy", credentials{u: "fixture", p: "test"}, map[string]any{"path": "/A/file", "to": to})
	if e != nil {
		if p, ok := e.(problem); !ok || p.code != code {
			t.Fatal(e)
		}
	} else if w.Code != code {
		t.Fatal(w.Code)
	}
}
