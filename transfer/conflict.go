package transfer

import (
	"context"
	"encoding/base64"
	"path"
	"strings"
	"unicode/utf8"
)

type baseKey struct{}

// MatchBase is called by the host inside its history/namespace lock.
// Empty means an older client. "-" is explicitly unversioned and never matches.
func MatchBase(ctx context.Context) string {
	s, _ := ctx.Value(baseKey{}).(string)
	return s
}

func validBase(base string) bool {
	if base == "-" {
		return true
	}
	if len(base) > 1024 {
		return false
	}
	raw, e := base64.RawURLEncoding.Strict().DecodeString(base)
	return e == nil && len(raw) > 0 && !strings.ContainsAny(string(raw), "\r\n\x00")
}

func (v receipt) requestedPath() string {
	if v.OriginalPath != "" {
		return v.OriginalPath
	}
	return v.Path
}

func validBinding(v receipt) bool {
	if v.KeepBoth && (v.Overwrite || v.Base != "") {
		return false
	}
	if v.Base != "" && !validBase(v.Base) {
		return false
	}
	if v.OriginalPath == "" {
		return v.Base == "" || v.Overwrite
	}
	return (v.KeepBoth || v.Base != "") && !v.Overwrite && validPath(v.OriginalPath) && path.Dir(v.OriginalPath) != "/" &&
		sessionID.MatchString(v.Temp) && v.Path == conflictName(v.OriginalPath, v.Temp) && validPath(v.Path)
}

func conflictName(p, nonce string) string {
	dir, name := path.Split(p)
	ext := path.Ext(name)
	if len(ext) > 32 || name == ext {
		ext = ""
	}
	stem := strings.TrimSuffix(name, ext)
	suffix := " (конфликт " + nonce[:12] + ")" + ext
	limit := min(255, 4096-len(dir)) - len(suffix)
	if limit < 1 {
		return ""
	}
	if len(stem) > limit {
		stem = stem[:limit]
		for !utf8.ValidString(stem) {
			stem = stem[:len(stem)-1]
		}
	}
	if stem == "" {
		stem = "_"
	}
	return dir + stem + suffix
}
