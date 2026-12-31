package transfer

import (
	"encoding/base64"
	"path"
	"strings"
	"testing"
	"unicode/utf8"
)

func TestKeepBothCreation(t *testing.T) {
	for _, before := range []bool{false, true} {
		f := createFixture(t)
		p := target + "1"
		if before {
			f.data[p] = "old"
		}
		start := req(1, "start", -1, "")
		start.Header.Set("X-Space-Keep-Both", "1")
		f.call(t, start, 200)
		f.call(t, req(1, "chunk", 0, "new"), 200)
		f.restart()
		if !before {
			f.data[p] = "old"
		}
		f.call(t, req(1, "finish", 3, ""), 202)
		f.wait(t, 1, 3, 204)
		f.restart()
		w := f.call(t, start, 200)
		b, e := base64.RawURLEncoding.DecodeString(w.Header().Get("X-Space-Conflict"))
		alt := string(b)
		if e != nil || path.Dir(alt) != path.Dir(p) || f.data[p] != "old" || f.data[alt] != "new" || len(f.data) != 2 {
			t.Fatal(alt, f.data, e)
		}
		if w.Header().Get("X-Space-Done") != "1" {
			t.Fatal("not done after restart")
		}
		f.call(t, req(1, "finish", 3, ""), 204)
	}
}

func TestConflictFilename(t *testing.T) {
	p := conflictName("/Team/"+strings.Repeat("ж", 125)+".zip", strings.Repeat("f", 48))
	if !utf8.ValidString(p) || !strings.HasSuffix(p, ").zip") || len(path.Base(p)) > 255 {
		t.Fatal(p)
	}
	if validBinding(receipt{Path: "/A/t", OriginalPath: "/B/t", Base: "-", Temp: strings.Repeat("f", 48)}) {
		t.Fatal("changed mount")
	}
}
