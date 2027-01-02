package main

import (
	"encoding/json"
	"errors"
	"maps"
	"net/http"
	"os"
	"path/filepath"
	"slices"
	"time"
)

// Persist folder IDs and account-level exclusions only. A blocked account
// cannot opt back in by reinstalling the client or rotating its device key.
type autoPolicy struct {
	Enabled map[string]bool `json:"enabled"`
	Blocked map[string]bool `json:"blocked"`
}

func (a *autoRegistry) load() error {
	if a.policy != nil {
		return nil
	}
	v := autoPolicy{map[string]bool{}, map[string]bool{}}
	b, err := os.ReadFile(a.path)
	if err == nil {
		if json.Unmarshal(b, &v) != nil || v.Enabled == nil || v.Blocked == nil {
			return errors.New("invalid AutoSwarm policy")
		}
	} else if !errors.Is(err, os.ErrNotExist) {
		return err
	}
	a.policy = &v
	return nil
}

func (a *autoRegistry) save(next autoPolicy) error {
	dir := filepath.Dir(a.path)
	f, err := os.CreateTemp(dir, ".autoswarm-*")
	if err != nil {
		return err
	}
	defer os.Remove(f.Name())
	err = json.NewEncoder(f).Encode(next)
	if err == nil {
		err = f.Sync()
	}
	if e := f.Close(); err == nil {
		err = e
	}
	if err != nil {
		return err
	}
	if err = os.Rename(f.Name(), a.path); err != nil {
		return err
	}
	a.policy = &next
	return syncArchiveDir(dir)
}

type autoStatus struct {
	Enabled []string            `json:"enabled"`
	Blocked []string            `json:"blocked"`
	Devices map[string][]string `json:"devices"`
	Labels  map[string]string   `json:"labels,omitempty"`
}

func (l *lanRegistry) autoSettings(info accountInfo, change bool, d map[string]any) (autoStatus, error) {
	var result autoStatus
	if !info.Owner {
		return result, denied
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	if err := l.auto.load(); err != nil {
		return result, err
	}
	now := time.Now()
	l.expireAuto(now)
	p := l.auto.policy
	if change {
		root, user := field(d, "folderId"), field(d, "username")
		on, ok := d["enabled"].(bool)
		if !ok || (root == "") == (user == "") {
			return result, bad
		}
		next := autoPolicy{maps.Clone(p.Enabled), maps.Clone(p.Blocked)}
		if root != "" {
			exists := slices.ContainsFunc(info.Folders, func(f folderInfo) bool { return autoRoot(f) && f.ID == root })
			if !exists && (on || !next.Enabled[root]) {
				return result, bad
			}
			if on {
				if !next.Enabled[root] && len(next.Enabled) >= 32 {
					return result, bad
				}
				next.Enabled[root] = true
			} else {
				delete(next.Enabled, root)
			}
		} else {
			if !memberName.MatchString(user) {
				return result, bad
			}
			if on {
				delete(next.Blocked, user)
			} else {
				if !next.Blocked[user] && len(next.Blocked) >= 8192 {
					return result, bad
				}
				next.Blocked[user] = true
			}
		}
		err := l.auto.save(next)
		if l.auto.policy != p {
			p = l.auto.policy
			for id, device := range l.auto.devices {
				if device.user == user && !on {
					delete(l.auto.devices, id)
				}
				if root != "" && !on {
					for name, folderID := range device.roots {
						if folderID == root {
							delete(device.roots, name)
						}
					}
				}
			}
			l.expireAuto(now)
		}
		if err != nil {
			return result, err
		}
	}
	result.Enabled = slices.Sorted(maps.Keys(p.Enabled))
	result.Blocked = slices.Sorted(maps.Keys(p.Blocked))
	result.Devices = map[string][]string{}
	for _, node := range l.auto.devices {
		result.Devices[node.user] = append(result.Devices[node.user], node.id[:8])
	}
	for _, ids := range result.Devices {
		slices.Sort(ids)
	}
	return result, nil
}

func (l *lanRegistry) manageAuto(w http.ResponseWriter, r *http.Request, c credentials, d map[string]any) error {
	if r.Method != "GET" && r.Method != "POST" {
		return bad
	}
	if limited("autoswarm-owner:"+c.u, 120) {
		return slow
	}
	if err := authenticate(r, c); err != nil {
		return err
	}
	info, err := rights(c.u)
	if err != nil || !info.Owner {
		return denied
	}
	result, err := l.autoSettings(info, r.Method == "POST", d)
	if err != nil {
		return err
	}
	result.Labels = make(map[string]string)
	for username := range result.Devices {
		result.Labels[username] = displayName(username)
	}
	for _, username := range result.Blocked {
		result.Labels[username] = displayName(username)
	}
	respond(w, 200, result)
	return nil
}
