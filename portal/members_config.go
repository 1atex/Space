package main

import (
	"bytes"
	"encoding/json"
	"math"
	"os"
	"path/filepath"
	"regexp"
	"runtime"
	"slices"
	"strings"
	"unicode"
	"unicode/utf8"
)

// Only memberError messages may cross the HTTP boundary.
type memberError string

func (e memberError) Error() string { return string(e) }

const (
	memberUnavailable    memberError = "Не удалось связаться с хранилищем. Попробуйте позже."
	memberMismatch       memberError = "Настройки папок и доступа не совпадают. Обратитесь к владельцу диска."
	memberDenied         memberError = "Доступ к диску закрыт."
	memberBadInvite      memberError = "Приглашение недействительно, истекло или уже использовано."
	memberOccupied       memberError = "Этот логин недоступен. Выберите другой."
	memberBadGrants      memberError = "Выберите существующие папки и укажите права чтения или записи."
	memberBadName        memberError = "Логин должен начинаться с буквы или цифры. Используйте 1–63 символа a–z, 0–9, _ или -."
	memberOwnerProtected memberError = "Права владельца менять нельзя."
	memberMissing        memberError = "Участник не найден."
)

func memberSafe(result map[string]any, err error) (map[string]any, error) {
	if err == nil {
		return result, nil
	}
	if _, ok := err.(memberError); ok {
		return nil, err
	}
	return nil, memberUnavailable
}

var (
	memberName     = regexp.MustCompile("^[a-z0-9][a-z0-9_-]{0,62}$")
	memberDevice   = regexp.MustCompile("(?i)^(con|prn|aux|nul|com[0-9]|lpt[0-9])([.]|$)")
	memberReserved = regexp.MustCompile("(?i)^(web|static|api|openapi|_space|space)$")
)

type memberGrants map[string]string
type memberSpace struct {
	ID      string   `json:"id"`
	Name    string   `json:"name"`
	GiB     int64    `json:"gib"`
	Members []string `json:"members,omitempty"`
	Readers []string `json:"readers,omitempty"`
}
type memberConfig struct {
	Owner   string        `json:"owner"`
	Spaces  []memberSpace `json:"spaces"`
	users   map[string]memberGrants
	folders map[string]bool
}

func memberReadConfig() (*memberConfig, error) {
	b, err := os.ReadFile("access.json")
	if err != nil {
		return nil, err
	}
	b = bytes.TrimPrefix(b, []byte{0xef, 0xbb, 0xbf})
	if !json.Valid(b) || !utf8.Valid(b) {
		return nil, memberMismatch
	}
	dec := json.NewDecoder(bytes.NewReader(b))
	dec.DisallowUnknownFields()
	var c memberConfig
	if dec.Decode(&c) != nil {
		return nil, memberMismatch
	}
	if err = c.plan(); err != nil {
		return nil, err
	}
	return &c, nil
}

// Validate every assignment before changing a single account. Folder IDs, not
// display names, bind invitations to their persistent server directories.
func (c *memberConfig) plan() error {
	if !memberName.MatchString(c.Owner) || len(c.Spaces) == 0 {
		return memberMismatch
	}
	c.users = map[string]memberGrants{c.Owner: {}}
	c.folders = map[string]bool{}
	names := map[string]bool{}
	var total int64
	for _, s := range c.Spaces {
		lower := strings.ToLower(s.Name)
		if !memberName.MatchString(s.ID) || c.folders[s.ID] || names[lower] ||
			len(s.Name) == 0 || len(s.Name) > 255 || s.Name != strings.TrimSpace(s.Name) || strings.HasSuffix(s.Name, ".") ||
			strings.ContainsAny(s.Name, "\\/:*?\"<>|") || strings.IndexFunc(s.Name, func(r rune) bool { return r < 32 }) >= 0 ||
			memberDevice.MatchString(s.Name) || memberReserved.MatchString(s.Name) ||
			s.GiB <= 0 || s.GiB > (math.MaxInt64-total)>>30 {
			return memberMismatch
		}
		total += s.GiB << 30
		c.folders[s.ID] = true
		names[lower] = true
		c.users[c.Owner][s.ID] = "write"
		for role, users := range map[string][]string{"write": s.Members, "read": s.Readers} {
			for _, name := range users {
				if !memberName.MatchString(name) || c.users[name][s.ID] != "" {
					return memberMismatch
				}
				if c.users[name] == nil {
					c.users[name] = memberGrants{}
				}
				c.users[name][s.ID] = role
			}
		}
	}
	return c.validateWorkspaces()
}

func (c *memberConfig) validate(grants memberGrants, empty bool) error {
	if grants == nil || (!empty && len(grants) == 0) {
		return memberBadGrants
	}
	for key, role := range grants {
		if !c.folders[key] || (role != "read" && role != "write") {
			return memberBadGrants
		}
	}
	return nil
}

func (c *memberConfig) parseGrants(input any, empty bool) (memberGrants, error) {
	var grants memberGrants
	b, err := json.Marshal(input)
	if err != nil || json.Unmarshal(b, &grants) != nil {
		return nil, memberBadGrants
	}
	return grants, c.validate(grants, empty)
}

func (c *memberConfig) change(name string, grants memberGrants) error {
	if name == c.Owner {
		return memberOwnerProtected
	}
	if err := c.validate(grants, true); err != nil {
		return err
	}
	remove := func(s string) bool { return s == name }
	for i := range c.Spaces {
		s := &c.Spaces[i]
		s.Members = slices.DeleteFunc(s.Members, remove)
		s.Readers = slices.DeleteFunc(s.Readers, remove)
		switch grants[s.ID] {
		case "write":
			s.Members = append(s.Members, name)
		case "read":
			s.Readers = append(s.Readers, name)
		}
	}
	return c.plan()
}

func (c *memberConfig) save() error {
	// Preserve the host-side access.json symlink in installations using /policy.
	target, err := filepath.EvalSymlinks("access.json")
	if err != nil {
		return err
	}
	dir := filepath.Dir(target)
	f, err := os.CreateTemp(dir, ".access-*")
	if err != nil {
		return err
	}
	defer os.Remove(f.Name())
	enc := json.NewEncoder(f)
	enc.SetIndent("", "  ")
	enc.SetEscapeHTML(false)
	err = enc.Encode(c)
	if err == nil {
		err = f.Sync()
	}
	if e := f.Close(); err == nil {
		err = e
	}
	if err != nil {
		return err
	}
	if err = os.Rename(f.Name(), target); err != nil {
		return err
	}
	if runtime.GOOS == "windows" {
		return nil
	}
	d, err := os.Open(dir)
	if err != nil {
		return err
	}
	defer d.Close()
	return d.Sync()
}

func memberPrintable(s string, minLen, maxLen int) bool {
	n := utf8.RuneCountInString(s)
	return n >= minLen && n <= maxLen && utf8.ValidString(s) && strings.IndexFunc(s, func(r rune) bool { return !unicode.IsPrint(r) }) == -1
}
