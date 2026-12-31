package transfer

import (
	"crypto/sha256"
	"encoding/base64"
	"testing"
)

func TestVerifiedChunkRetry(t *testing.T) {
	f := createFixture(t)
	f.call(t, req(1, "start", 6, ""), 200)
	f.call(t, req(1, "chunk", 0, "abc"), 200)
	send := func(body, original string, want int) {
		r := req(1, "chunk", 3, body)
		sum := sha256.Sum256([]byte(original))
		r.Header.Set("X-Space-Chunk-SHA256", base64.StdEncoding.EncodeToString(sum[:]))
		f.call(t, r, want)
	}
	send("dEf", "def", 422)
	f.restart()
	if off := f.call(t, req(1, "start", 6, ""), 200).Header().Get("X-Space-Offset"); off != "3" {
		t.Fatal(off)
	}
	malformed := req(1, "chunk", 3, "def")
	malformed.Header.Set("X-Space-Chunk-SHA256", "")
	f.call(t, malformed, 400)
	send("def", "def", 200)
	send("def", "xyz", 422)
	send("def", "def", 200)
	if off := f.call(t, req(1, "status", 0, ""), 200).Header().Get("X-Space-Offset"); off != "6" {
		t.Fatal(off)
	}
}
