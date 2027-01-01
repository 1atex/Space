package main

import (
	"crypto/sha256"
	"database/sql"
	"encoding/hex"
	"encoding/json"
	"io"
	"maps"
	"net/http"
	"slices"
	"strings"
)

type teamInput struct {
	Format   string            `json:"format"`
	Text     string            `json:"text"`
	Mapping  map[string]string `json:"mapping"`
	Revision string            `json:"revision"`
}

type teamPlan struct {
	Folders    []teamFolder `json:"folders"`
	Existing   []teamFolder `json:"existing"`
	Groups     []teamGroup  `json:"groups"`
	KeptGroups []string     `json:"keptGroups"`
	Members    []teamMember `json:"members"`
	KeptRoles  []teamMember `json:"keptRoles"`
	Skipped    []string     `json:"skipped"`
	Revision   string       `json:"revision"`
	accounts   map[string]int64
	direct     map[string]memberGrants
	roots      map[string]string
}

func (s *memberStore) planTeam(d teamDocument, mapping map[string]string, groups groupList) (*teamPlan, error) {
	plan := &teamPlan{accounts: map[string]int64{}, direct: map[string]memberGrants{}, roots: map[string]string{}}
	if len(mapping) != len(d.Members) {
		return nil, teamMapping
	}
	byName := map[string]memberSpace{}
	for _, f := range s.config.Spaces {
		if _, kind := workspaceField(f.ID); kind == "" {
			byName[f.Name] = f
		}
	}
	for _, f := range d.Folders {
		if current, ok := byName[f.Name]; ok {
			plan.roots[f.Name] = current.ID
			plan.Existing = append(plan.Existing, teamFolder{current.Name, current.GiB})
			continue
		}
		if e := s.freshName(f.Name); e != nil {
			return nil, e
		}
		plan.Folders = append(plan.Folders, f)
	}
	for _, u := range d.Members {
		name, ok := mapping[u.Username]
		if !ok {
			return nil, teamMapping
		}
		if name == "" {
			plan.Skipped = append(plan.Skipped, u.Username)
			continue
		}
		if s.config.users[name] == nil || name == s.config.Owner || plan.accounts[name] != 0 {
			return nil, teamMapping
		}
		account, e := s.activeUser(name)
		if e != nil {
			return nil, e
		}
		inherited, _, _ := groups.inherited(name)
		current, e := s.individual(name, account.ID, inherited)
		if e != nil {
			return nil, e
		}
		plan.accounts[name] = account.ID
		plan.direct[name] = current
		extra, kept := memberGrants{}, memberGrants{}
		for folder, role := range u.Grants {
			if old := current[plan.roots[folder]]; old != "" {
				if old != role {
					kept[folder] = old
				}
				continue
			}
			extra[folder] = role
		}
		if len(extra) > 0 {
			plan.Members = append(plan.Members, teamMember{name, extra})
		}
		if len(kept) > 0 {
			plan.KeptRoles = append(plan.KeptRoles, teamMember{name, kept})
		}
	}
	for _, g := range d.Groups {
		if slices.ContainsFunc(groups, func(cur accessGroup) bool { return strings.EqualFold(cur.Name, g.Name) }) {
			plan.KeptGroups = append(plan.KeptGroups, g.Name)
			continue
		}
		add := teamGroup{Name: g.Name, Grants: g.Grants, Members: []string{}}
		for _, source := range g.Members {
			if name := mapping[source]; name != "" {
				add.Members = append(add.Members, name)
			}
		}
		slices.Sort(add.Members)
		plan.Groups = append(plan.Groups, add)
	}
	if len(groups)+len(plan.Groups) > 128 {
		return nil, groupInvalid
	}
	// Include persistent mount and account identities in the preview revision.
	// An identically named replacement account must never inherit an approval.
	raw, err := json.Marshal([]any{d, mapping, s.config, groups, plan.accounts, plan})
	if err != nil {
		return nil, err
	}
	hash := sha256.Sum256(raw)
	plan.Revision = hex.EncodeToString(hash[:])
	return plan, nil
}

func (s *memberStore) applyTeam(p *teamPlan, owner *memberUser, groups groupList) error {
	// New roots start private. Each uses the recoverable mount operation. A
	// retry after a failed mount sees the completed roots and keeps their IDs.
	for _, f := range p.Folders {
		result, e := s.createShared(owner, map[string]any{"name": f.Name, "gib": int(f.GiB)})
		if e != nil {
			return e
		}
		p.roots[f.Name] = field(result, "id")
	}
	resolve := func(grants memberGrants) memberGrants {
		out := memberGrants{}
		for n, r := range grants {
			out[p.roots[n]] = r
		}
		return out
	}
	affected := map[string]bool{}
	for _, u := range p.Members {
		maps.Copy(p.direct[u.Username], resolve(u.Grants))
		affected[u.Username] = true
	}
	next := slices.Clone(groups)
	s.checkedFolders = make(map[string]bool)
	defer func() { s.checkedFolders = nil }()
	for _, g := range p.Groups {
		grants := resolve(g.Grants)
		if e := s.config.validate(grants, false); e != nil {
			return e
		}
		if e := s.checkGrantFolders(grants); e != nil {
			return e
		}
		next = append(next, accessGroup{ID: memberRandomHex(12), Rev: memberRandomHex(12), Name: g.Name, Grants: grants, Members: g.Members})
		for _, name := range g.Members {
			affected[name] = true
		}
	}
	effective := map[string]memberGrants{}
	for name := range affected {
		inherited, _, _ := next.inherited(name)
		effective[name] = combine(p.direct[name], inherited)
		if e := s.config.validate(effective[name], false); e != nil {
			return e
		}
		if e := s.checkGrantFolders(effective[name]); e != nil {
			return e
		}
	}
	// Define all permission changes atomically and reuse the per-account
	// recovery journal to reconcile DAV if the process or connection stops.
	e := s.transaction(func(tx *sql.Tx) error {
		for _, g := range next[len(groups):] {
			if e := g.save(tx); e != nil {
				return e
			}
		}
		for name, grants := range effective {
			id := p.accounts[name]
			inherited, _, _ := next.inherited(name)
			if e := writeSources(tx, name, id, p.direct[name], inherited); e != nil {
				return e
			}
			if maps.Equal(s.config.users[name], grants) {
				continue
			}
			raw, e := json.Marshal(grants)
			if e != nil {
				return e
			}
			if _, e = tx.Exec("INSERT INTO group_pending(login,account,grants) VALUES(?,?,?)", name, id, string(raw)); e != nil {
				return e
			}
		}
		return nil
	})
	if e != nil {
		return e
	}
	return s.finishGroups()
}

func teamAction(actor, op string, in teamInput) (map[string]any, error) {
	return memberSafe(memberWithStore(func(s *memberStore) (map[string]any, error) {
		if actor != s.config.Owner {
			return nil, memberDenied
		}
		if e := s.authenticate(); e != nil {
			return nil, e
		}
		owner, e := s.activeUser(actor)
		if e != nil {
			return nil, e
		}
		groups, e := s.groups()
		if e != nil {
			return nil, e
		}
		if op == "team-export" {
			d, e := teamExport(s, groups)
			if e != nil {
				return nil, e
			}
			var out string
			switch in.Format {
			case "csv":
				out = d.csv()
			case "json":
				raw, e := json.MarshalIndent(d, "", "  ")
				if e != nil {
					return nil, e
				}
				out = string(raw)
			default:
				return nil, teamInvalid
			}
			return map[string]any{"text": out}, nil
		}
		d, e := teamRead(in.Format, in.Text)
		if e != nil {
			return nil, e
		}
		if op == "team-inspect" {
			source, target := []string{}, []string{}
			for _, m := range d.Members {
				source = append(source, m.Username)
			}
			for name := range s.config.users {
				if name != actor {
					target = append(target, name)
				}
			}
			slices.Sort(target)
			return map[string]any{"source": source, "target": target}, nil
		}
		p, e := s.planTeam(d, in.Mapping, groups)
		if e != nil {
			return nil, e
		}
		switch op {
		case "team-preview":
			return map[string]any{"plan": p}, nil
		case "team-apply":
			if in.Revision != p.Revision {
				return nil, teamStale
			}
			defer notifyChange()
			if e = s.applyTeam(p, owner, groups); e != nil {
				return nil, e
			}
			return map[string]any{"ok": true}, nil
		}
		return nil, memberDenied
	}))
}

func teamAPI(w http.ResponseWriter, r *http.Request, c credentials, op string) error {
	if r.Method != "POST" {
		return bad
	}
	if limited("team:"+c.u, 60) {
		return slow
	}
	if e := authenticate(r, c); e != nil {
		return e
	}
	a, e := rights(c.u)
	if e != nil || !a.Owner {
		return denied
	}
	dec := json.NewDecoder(http.MaxBytesReader(w, r.Body, 6*teamMaxBytes+256*1024))
	dec.DisallowUnknownFields()
	var in teamInput
	if dec.Decode(&in) != nil || dec.Decode(new(any)) != io.EOF {
		return bad
	}
	result, e := teamAction(c.u, op, in)
	if e == memberDenied {
		return denied
	}
	if e == teamStale {
		return problem{409, e.Error()}
	}
	if e != nil {
		return problem{400, e.Error()}
	}
	respond(w, 200, result)
	return nil
}
