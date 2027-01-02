package main

import (
	"bytes"
	"crypto/hmac"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"image/png"
	"net/http"
	"os"
	"runtime"
	"strings"
	"time"
)

const (
	setupFile    = "setup.json"
	setupDone    = "setup-complete.json"
	setupAttempt = ".setup-attempt"
)

type setupGrant struct {
	Owner   string `json:"owner"`
	SHA256  string `json:"sha256"`
	Expires int64  `json:"expires"`
}

type cloudBrand struct {
	Cloud string `json:"cloud,omitempty"`
	Logo  string `json:"logo,omitempty"`
}

func checkSetup(code string) (g setupGrant, valid bool) {
	if _, err := os.Lstat(setupDone); !os.IsNotExist(err) || len(code) < 20 || len(code) > 256 {
		return
	}
	info, err := os.Lstat(setupFile)
	if err != nil || !info.Mode().IsRegular() || info.Size() > 2048 || runtime.GOOS != "windows" && info.Mode().Perm()&0077 != 0 {
		return
	}
	b, err := os.ReadFile(setupFile)
	if err != nil || json.Unmarshal(b, &g) != nil || g.Expires <= time.Now().Unix() || !memberName.MatchString(g.Owner) {
		return
	}
	expected, err := hex.DecodeString(g.SHA256)
	sum := sha256.Sum256([]byte(code))
	return g, err == nil && hmac.Equal(sum[:], expected)
}

func setupBrand(d map[string]any) (cloudBrand, error) {
	b := cloudBrand{Cloud: strings.TrimSpace(field(d, "cloud"))}
	if !memberPrintable(b.Cloud, 1, 40) {
		return b, bad
	}
	encoded := field(d, "logo")
	if encoded == "" {
		return b, nil
	}
	raw, err := base64.StdEncoding.DecodeString(encoded)
	if err != nil || len(raw) > 20*1024 {
		return b, bad
	}
	cfg, err := png.DecodeConfig(bytes.NewReader(raw))
	if err != nil || cfg.Width > 64 || cfg.Height > 64 {
		return b, bad
	}
	img, err := png.Decode(bytes.NewReader(raw))
	if err != nil {
		return b, bad
	}
	var buf bytes.Buffer
	if err := png.Encode(&buf, img); err != nil {
		return b, bad
	}
	b.Logo = base64.StdEncoding.EncodeToString(buf.Bytes())
	return b, nil
}

func readBrand() cloudBrand {
	var b cloudBrand
	raw, err := os.ReadFile(setupDone)
	if err != nil || json.Unmarshal(raw, &b) != nil {
		return cloudBrand{}
	}
	return b
}

func saveSetup(path string, value any) error {
	f, err := os.CreateTemp(".", ".setup-*")
	if err != nil {
		return err
	}
	defer os.Remove(f.Name())
	err = json.NewEncoder(f).Encode(value)
	if err == nil {
		err = f.Sync()
	}
	if e := f.Close(); err == nil {
		err = e
	}
	if err == nil {
		err = os.Rename(f.Name(), path)
	}
	if err == nil {
		err = syncArchiveDir(".")
	}
	return err
}

// If a PUT succeeds but the reply is lost, only the same password can
// be retried. The random setup code is never stored alongside the proof.
func reserveSetup(g setupGrant, code, password string) error {
	mac := hmac.New(sha256.New, []byte(code))
	mac.Write([]byte(password))
	proof := hex.EncodeToString(mac.Sum(nil))
	var attempt struct{ Digest, Proof string }
	raw, err := os.ReadFile(setupAttempt)
	if err == nil {
		if json.Unmarshal(raw, &attempt) != nil {
			return denied
		}
		if attempt.Digest == g.SHA256 {
			if !hmac.Equal([]byte(attempt.Proof), []byte(proof)) {
				return denied
			}
			return nil
		}
	} else if !os.IsNotExist(err) {
		return err
	}
	attempt.Digest, attempt.Proof = g.SHA256, proof
	return saveSetup(setupAttempt, attempt)
}

func setupOwner(code string, d map[string]any, preview bool) (map[string]any, error) {
	if _, ok := checkSetup(code); !ok {
		return nil, denied
	}
	return memberWithStore(func(s *memberStore) (map[string]any, error) {
		g, ok := checkSetup(code)
		if !ok || g.Owner != s.config.Owner || len(s.config.users) != 1 || len(s.config.Spaces) != 1 {
			return nil, denied
		}
		if mfa != nil {
			mfa.RLock()
			enrolled := mfa.protected[g.Owner]
			mfa.RUnlock()
			if enrolled {
				return nil, denied
			}
		}
		folder := s.config.Spaces[0]
		result := map[string]any{"username": g.Owner, "folderId": folder.ID, "name": folder.Name, "gib": folder.GiB}
		if preview {
			return result, nil
		}
		password := field(d, "password")
		if !validMemberPassword(g.Owner, password) {
			return nil, bad
		}
		brand, err := setupBrand(d)
		if err != nil {
			return nil, err
		}
		if err = s.authenticate(); err != nil {
			return nil, err
		}
		user, err := s.activeUser(g.Owner)
		if err != nil {
			return nil, err
		}
		body, err := memberBody(g.Owner, user.memberPolicy, user)
		if err != nil {
			return nil, err
		}
		body["password"] = password
		if time.Now().Unix() >= g.Expires {
			return nil, denied
		}
		if err = reserveSetup(g, code, password); err != nil {
			return nil, err
		}
		if err = s.admin.request("PUT", "/users/"+g.Owner+"?disconnect=1", body, nil, false); err != nil {
			return nil, err
		}
		if err = saveSetup(setupDone, brand); err != nil {
			return nil, err
		}
		// The durable marker wins even if cleanup is interrupted.
		_ = os.Remove(setupFile)
		_ = os.Remove(setupAttempt)
		return result, nil
	})
}

func setupAPI(w http.ResponseWriter, r *http.Request, op string, d map[string]any) error {
	if op == "brand" && r.Method == "GET" {
		respond(w, 200, readBrand())
		return nil
	}
	if op == "brand" || r.Method != "POST" || r.URL.RawQuery != "" {
		return bad
	}
	if limited("setup:"+clientIP(r), 16) {
		return slow
	}
	result, err := setupOwner(strings.TrimSpace(field(d, "code")), d, op == "setup-check")
	if err != nil {
		return err
	}
	respond(w, 200, result)
	return nil
}
