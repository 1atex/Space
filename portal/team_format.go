package main

import (
	"encoding/csv"
	"encoding/json"
	"io"
	"maps"
	"slices"
	"strconv"
	"strings"
	"unicode/utf8"
)

// Stable names, never internal storage IDs, account IDs, tokens or passwords.
type teamDocument struct {
	Version int          `json:"version"`
	Folders []teamFolder `json:"folders"`
	Members []teamMember `json:"members"`
	Groups  []teamGroup  `json:"groups"`
}
type teamFolder struct {
	Name string `json:"name"`
	GiB  int64  `json:"quotaGiB"`
}
type teamMember struct {
	Username string       `json:"username"`
	Grants   memberGrants `json:"grants"`
}
type teamGroup struct {
	Name    string       `json:"name"`
	Members []string     `json:"members"`
	Grants  memberGrants `json:"grants"`
}

const (
	teamMaxBytes             = 1 << 20
	teamInvalid  memberError = "Проверьте формат CSV или JSON версии 1, имена папок, роли и лимиты."
	teamMapping  memberError = "Укажите разные действующие аккаунты для сопоставления или пропустите участника."
	teamStale    memberError = "Состав команды или права изменились. Проверьте перенос заново."
)

func teamExport(s *memberStore, gs groupList) (teamDocument, error) {
	doc := teamDocument{Version: 1, Folders: []teamFolder{}, Members: []teamMember{}, Groups: []teamGroup{}}
	names := map[string]string{}
	for _, f := range s.config.Spaces {
		if _, kind := workspaceField(f.ID); kind != "" {
			continue
		}
		doc.Folders = append(doc.Folders, teamFolder{f.Name, f.GiB})
		names[f.ID] = f.Name
	}
	convert := func(grants memberGrants) memberGrants {
		result := memberGrants{}
		for id, role := range grants {
			if names[id] != "" {
				result[names[id]] = role
			}
		}
		return result
	}
	for _, login := range slices.Sorted(maps.Keys(s.config.users)) {
		if login == s.config.Owner {
			continue
		}
		inherited, _, _ := gs.inherited(login)
		direct, e := s.individual(login, 0, inherited)
		if e != nil {
			return doc, e
		}
		if len(convert(s.config.users[login])) > 0 {
			doc.Members = append(doc.Members, teamMember{login, convert(direct)})
		}
	}
	for _, g := range gs {
		if grants := convert(g.Grants); len(grants) > 0 {
			doc.Groups = append(doc.Groups, teamGroup{g.Name, g.Members, grants})
		}
	}
	return doc, nil
}

// Spreadsheet programs can interpret names beginning with operators as formulas.
// Double a leading apostrophe as well to keep the escaping reversible.
func teamFormula(s string) bool {
	r, _ := utf8.DecodeRuneInString(s)
	return strings.ContainsRune("=+-@'＝＋－＠", r)
}
func teamCell(s string) string {
	if teamFormula(s) {
		return "'" + s
	}
	return s
}
func teamUncell(s string) string {
	if len(s) > 1 && s[0] == '\'' && teamFormula(s[1:]) {
		return s[1:]
	}
	return s
}

var teamHeader = []string{"username", "group", "folder", "role", "quotaGiB"}

func (d teamDocument) csv() string {
	var b strings.Builder
	b.WriteRune('\ufeff')
	w := csv.NewWriter(&b)
	w.UseCRLF = true
	w.Write(teamHeader)
	for _, f := range d.Folders {
		w.Write([]string{"", "", teamCell(f.Name), "", strconv.FormatInt(f.GiB, 10)})
	}
	for _, u := range d.Members {
		if len(u.Grants) == 0 {
			w.Write([]string{u.Username, "", "", "", ""})
		}
		for _, n := range slices.Sorted(maps.Keys(u.Grants)) {
			w.Write([]string{u.Username, "", teamCell(n), u.Grants[n], ""})
		}
	}
	for _, g := range d.Groups {
		for _, n := range slices.Sorted(maps.Keys(g.Grants)) {
			w.Write([]string{"", teamCell(g.Name), teamCell(n), g.Grants[n], ""})
		}
		for _, login := range g.Members {
			w.Write([]string{login, teamCell(g.Name), "", "", ""})
		}
	}
	w.Flush()
	return b.String()
}

func teamReadCSV(text string) (teamDocument, error) {
	d := teamDocument{Version: 1}
	r := csv.NewReader(strings.NewReader(text))
	header, err := r.Read()
	if err != nil || !slices.Equal(header, teamHeader) {
		return d, teamInvalid
	}
	users, groups, folders := map[string]int{}, map[string]int{}, map[string]int{}
	joined := map[[2]string]bool{}
	for {
		row, err := r.Read()
		if err == io.EOF {
			break
		}
		if err != nil {
			return d, teamInvalid
		}
		login, group, folder, role, quota := row[0], teamUncell(row[1]), teamUncell(row[2]), row[3], row[4]
		if folder == "" && (role != "" || quota != "" || login == "") || folder != "" && (role == "") != (group == "" && login == "") {
			return d, teamInvalid
		}
		var grants memberGrants
		if folder != "" {
			if _, ok := folders[folder]; !ok {
				folders[folder] = len(d.Folders)
				d.Folders = append(d.Folders, teamFolder{Name: folder})
			}
			if quota != "" {
				n, e := strconv.ParseInt(quota, 10, 64)
				f := &d.Folders[folders[folder]]
				if e != nil || n < 1 || n > 10240 || f.GiB != 0 && n != f.GiB {
					return d, teamInvalid
				}
				f.GiB = n
			}
		}
		if login != "" {
			if _, ok := users[login]; !ok {
				users[login] = len(d.Members)
				d.Members = append(d.Members, teamMember{login, memberGrants{}})
			}
			grants = d.Members[users[login]].Grants
		}
		if group != "" {
			if _, ok := groups[group]; !ok {
				groups[group] = len(d.Groups)
				d.Groups = append(d.Groups, teamGroup{group, []string{}, memberGrants{}})
			}
			g := &d.Groups[groups[group]]
			if key := [2]string{login, group}; login != "" && !joined[key] {
				g.Members = append(g.Members, login)
				joined[key] = true
			}
			grants = g.Grants
		}
		if role != "" {
			if grants[folder] != "" && grants[folder] != role {
				return d, teamInvalid
			}
			grants[folder] = role
		}
		if len(d.Folders) > 256 || len(d.Members) > 1000 || len(d.Groups) > 128 {
			return d, teamInvalid
		}
	}
	for i := range d.Folders {
		if d.Folders[i].GiB == 0 {
			d.Folders[i].GiB = 10
		}
	}
	for i := range d.Groups {
		slices.Sort(d.Groups[i].Members)
	}
	return d, nil
}

// A second grants object would otherwise merge with earlier permissions
// during decoding. Reject ambiguous input before showing a preview.
func teamUnique(dec *json.Decoder, depth int, grants bool) bool {
	if depth > 6 {
		return false
	}
	tok, e := dec.Token()
	if e != nil {
		return false
	}
	switch tok {
	case json.Delim('{'):
		seen := map[string]bool{}
		for dec.More() {
			k, e := dec.Token()
			key, ok := k.(string)
			if e != nil || !ok {
				return false
			}
			if !grants {
				key = strings.ToLower(key)
			}
			if seen[key] || !teamUnique(dec, depth+1, key == "grants") {
				return false
			}
			seen[key] = true
		}
	case json.Delim('['):
		for dec.More() {
			if !teamUnique(dec, depth+1, false) {
				return false
			}
		}
	default:
		return true
	}
	_, e = dec.Token()
	return e == nil
}

func teamRead(format, text string) (teamDocument, error) {
	var d teamDocument
	if len(text) > teamMaxBytes || !utf8.ValidString(text) {
		return d, teamInvalid
	}
	text = strings.TrimPrefix(text, "\ufeff")
	switch format {
	case "csv":
		var e error
		if d, e = teamReadCSV(text); e != nil {
			return d, e
		}
	case "json":
		if !teamUnique(json.NewDecoder(strings.NewReader(text)), 0, false) {
			return d, teamInvalid
		}
		dec := json.NewDecoder(strings.NewReader(text))
		dec.DisallowUnknownFields()
		if dec.Decode(&d) != nil || dec.Decode(new(any)) != io.EOF {
			return d, teamInvalid
		}
	default:
		return d, teamInvalid
	}
	if d.Version != 1 || len(d.Folders) == 0 || len(d.Folders) > 256 || len(d.Members) > 1000 || len(d.Groups) > 128 {
		return d, teamInvalid
	}
	logins, groups, folders, folded := map[string]bool{}, map[string]bool{}, map[string]bool{}, map[string]bool{}
	for _, f := range d.Folders {
		lower := strings.ToLower(f.Name)
		if folded[lower] || !workspaceLabelValid(f.Name) || f.GiB < 1 || f.GiB > 10240 {
			return d, teamInvalid
		}
		folded[lower], folders[f.Name] = true, true
	}
	valid := func(g memberGrants) bool {
		for name, role := range g {
			if !folders[name] || role != "read" && role != "write" {
				return false
			}
		}
		return true
	}
	for _, u := range d.Members {
		if !memberName.MatchString(u.Username) || logins[u.Username] || !valid(u.Grants) {
			return d, teamInvalid
		}
		logins[u.Username] = true
	}
	for _, g := range d.Groups {
		lower := strings.ToLower(g.Name)
		if !workspaceLabelValid(g.Name) || groups[lower] || len(g.Members) > 200 || len(g.Grants) == 0 || len(g.Grants) > 64 || !valid(g.Grants) {
			return d, teamInvalid
		}
		groups[lower] = true
		seen := map[string]bool{}
		for _, name := range g.Members {
			if !logins[name] || seen[name] {
				return d, teamInvalid
			}
			seen[name] = true
		}
	}
	return d, nil
}
