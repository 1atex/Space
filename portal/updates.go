package main

import (
	"bytes"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"io"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"regexp"
	"sync"
	"time"
)

// Signing is performed offline. The client verifies the RSA PKCS#1 v1.5
// SHA-256 signature with its pinned key over this UTF-8 message (LF, no BOM):
// SpaceDrive/update/v1\n<version>\n<size decimal>\n<sha256 lowercase>\n
type updateManifest struct {
	Version   string `json:"version"`
	Size      int64  `json:"size"`
	SHA256    string `json:"sha256"`
	Signature string `json:"signature"`
}

var versionPattern = regexp.MustCompile("^(0|[1-9][0-9]{0,5})[.](0|[1-9][0-9]{0,5})[.](0|[1-9][0-9]{0,5})$")
var digestPattern = regexp.MustCompile("^[a-f0-9]{64}$")

type release struct {
	manifest updateManifest
	binary   []byte
	info     os.FileInfo
}

var releaseMu sync.Mutex
var cachedRelease *release

func installerPath() string { return env("SPACE_INSTALLER", "/downloads/Space.exe") }

func decodeManifest(b []byte) (updateManifest, bool) {
	var m updateManifest
	if len(b) > 16384 || json.Unmarshal(b, &m) != nil || !versionPattern.MatchString(m.Version) ||
		m.Size <= 0 || m.Size > 128<<20 || !digestPattern.MatchString(m.SHA256) {
		return m, false
	}
	sig, err := base64.StdEncoding.Strict().DecodeString(m.Signature)
	// Validate the envelope, never interpret a signature as proof of authenticity
	// here. Authentication of an update remains entirely in the Windows client.
	return m, err == nil && (len(sig) == 256 || len(sig) == 384 || len(sig) == 512) && base64.StdEncoding.EncodeToString(sig) == m.Signature
}

// Pin the verified bytes, not just a filename. Replacing the binary between
// the manifest request and download cannot substitute a different build.
func currentRelease() *release {
	releaseMu.Lock()
	defer releaseMu.Unlock()
	name := installerPath()
	manifest, err := os.Open(filepath.Join(filepath.Dir(name), "update.json"))
	if err != nil {
		return nil
	}
	b, err := io.ReadAll(io.LimitReader(manifest, 16385))
	manifest.Close()
	if err != nil {
		return nil
	}
	m, ok := decodeManifest(b)
	if !ok {
		return nil
	}
	f, err := os.Open(name)
	if err != nil {
		return nil
	}
	defer f.Close()
	info, err := f.Stat()
	if err != nil || !info.Mode().IsRegular() || info.Size() != m.Size {
		return nil
	}
	if prev := cachedRelease; prev != nil && prev.manifest == m && os.SameFile(info, prev.info) && info.ModTime().Equal(prev.info.ModTime()) {
		return prev
	}
	binary, err := io.ReadAll(io.LimitReader(f, m.Size+1))
	if err != nil || int64(len(binary)) != m.Size {
		return nil
	}
	sum := sha256.Sum256(binary)
	if hex.EncodeToString(sum[:]) != m.SHA256 {
		return nil
	}
	cachedRelease = &release{manifest: m, binary: binary, info: info}
	return cachedRelease
}

func serveUpdate(w http.ResponseWriter, r *http.Request) {
	snapshot := currentRelease()
	if snapshot == nil {
		http.NotFound(w, r)
		return
	}
	if rolloutResponse(w, r, snapshot.manifest) {
		respond(w, http.StatusOK, snapshot.manifest)
	}
}

func serveInstaller(w http.ResponseWriter, r *http.Request) {
	q, err := url.ParseQuery(r.URL.RawQuery)
	if err != nil {
		http.NotFound(w, r)
		return
	}
	var input io.ReadSeeker
	if digests, pinned := q["sha256"]; pinned {
		if len(digests) != 1 || !digestPattern.MatchString(digests[0]) {
			http.NotFound(w, r)
			return
		}
		snapshot := currentRelease()
		if snapshot == nil || snapshot.manifest.SHA256 != digests[0] {
			http.NotFound(w, r)
			return
		}
		input = bytes.NewReader(snapshot.binary)
		w.Header().Set("ETag", "\""+digests[0]+"\"")
	} else {
		// Existing manual download URLs continue to work before the first release.
		f, err := os.Open(installerPath())
		if err != nil {
			http.NotFound(w, r)
			return
		}
		defer f.Close()
		if info, err := f.Stat(); err != nil || !info.Mode().IsRegular() {
			http.NotFound(w, r)
			return
		}
		input = f
	}
	w.Header().Set("Content-Disposition", "attachment; filename=Space.exe")
	w.Header().Set("Content-Type", "application/octet-stream")
	http.ServeContent(w, r, "Space.exe", time.Time{}, input)
}
