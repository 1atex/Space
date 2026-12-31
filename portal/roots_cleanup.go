package main

import (
	"context"
	"database/sql"
	"errors"
	"log"
	"net/http"
	"time"
)

var archiveWake = make(chan struct{}, 1)

func wakeArchiveCleanup() {
	select {
	case archiveWake <- struct{}{}:
	default:
	}
}

func runArchiveCleanup() {
	tick := time.NewTicker(time.Hour)
	defer tick.Stop()
	for {
		if e := cleanupRoots(); e != nil {
			log.Print("Space: archived folder cleanup pending")
		}
		select {
		case <-tick.C:
		case <-archiveWake:
		}
	}
}

// Mark a due archive as irreversible while holding the same lock as restore.
// No file I/O or long-running deletion happens under the membership lock.
func cleanupRoots() error {
	var lastID string
	var lastError error
	for {
		var f archivedRoot
		_, e := memberWithStore(func(s *memberStore) (map[string]any, error) {
			e := f.scan(s.db.QueryRow(archiveSelect+" WHERE (purging=1 OR expires<=?) AND id>? ORDER BY id LIMIT 1", time.Now().Unix(), lastID))
			if e != nil {
				return nil, e
			}
			if !memberName.MatchString(f.ID) || s.config.folders[f.ID] || f.GiB <= 0 || f.GiB > 1<<33-1 {
				return nil, memberMismatch
			}
			_, e = s.db.Exec("UPDATE root_archive SET purging=1 WHERE id=?", f.ID)
			return nil, e
		})
		if errors.Is(e, sql.ErrNoRows) {
			return lastError
		}
		if e != nil {
			return e
		}
		lastID = f.ID
		if e = emptyArchive(f); e != nil {
			lastError = e
			continue
		}
		_, e = memberWithStore(func(s *memberStore) (map[string]any, error) {
			if s.config.folders[f.ID] {
				return nil, memberMismatch
			}
			_, e := s.db.Exec("DELETE FROM root_archive WHERE id=? AND purging=1 AND archived=?", f.ID, f.Archived)
			return nil, e
		})
		if e != nil {
			return e
		}
		changed()
	}
}

func (a *memberAdmin) detachedFolder(id string) error {
	var f struct {
		memberFolder
		Users  []string `json:"users"`
		Groups []string `json:"groups"`
	}
	if e := a.request("GET", "/folders/"+id, nil, &f, false); e != nil {
		return e
	}
	if f.Name != id || len(f.Users) > 0 || len(f.Groups) > 0 {
		return memberMismatch
	}
	return f.check(id)
}

// Use a short-lived internal DAV identity, scoped to this detached mount.
// Delete only verified immediate descendants, never a constructed disk path.
func emptyArchive(f archivedRoot) error {
	a, e := memberLogin()
	if e != nil {
		return e
	}
	defer a.logout()
	if e = a.detachedFolder(f.ID); e != nil {
		return e
	}
	c := credentials{u: "sdclean_" + memberRandomHex(12), p: token() + "1aA!"}
	policy := memberPolicy{
		Status: 1, Permissions: map[string][]string{"/": {"list"}, "/Archive": {"list", "delete"}},
		Mounts:  []memberMount{{Name: f.ID, Path: "/Archive", Quota: f.GiB << 30}},
		Filters: memberFilters{Web: []string{"shares-disabled"}, Expiry: 7},
	}
	b, e := memberBody(c.u, policy, nil)
	if e != nil {
		return e
	}
	b["password"] = c.p
	b["description"] = "Temporary Space archive cleanup"
	b["home_dir"] = "/srv/sftpgo/data/drop-homes"
	b["expiration_date"] = time.Now().Add(10 * time.Minute).UnixMilli()
	if e = a.request("POST", "/users", b, nil, false); e != nil {
		return e
	}
	defer func() { _ = a.request("DELETE", "/users/"+c.u, nil, nil, true) }()
	ctx, cancel := context.WithTimeout(context.Background(), 8*time.Minute)
	defer cancel()
	r := (&http.Request{Header: make(http.Header), RemoteAddr: "127.0.0.1:0"}).WithContext(ctx)
	entries, e := davItems(r, c, "/Archive", false, true)
	if e != nil {
		return e
	}
	for _, item := range entries {
		if e = mutate(r, c, "DELETE", "/Archive/"+item.Name, ""); e != nil {
			return e
		}
	}
	entries, e = davItems(r, c, "/Archive", false, true)
	if e != nil {
		return e
	}
	if len(entries) != 0 {
		return rootBusy
	}
	if historyJournal != nil {
		if _, e = historyJournal.db.Exec("UPDATE events SET expires=0 WHERE space=? AND pending=0", f.ID); e != nil {
			return e
		}
		if e = historyJournal.expire(time.Now()); e != nil {
			return e
		}
	}
	return nil
}
