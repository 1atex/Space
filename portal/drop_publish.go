package main

import (
	"context"
	"io"
	"log"
	"net/http"
	"os"
	"strings"
	"time"
)

// Each publication gets a short-lived internal DAV identity. Its random
// password never leaves this process over the public API or enters SQLite.
func dropGuest(a *memberAdmin, folder memberSpace, grouped bool) (credentials, error) {
	user := "sdguest_" + memberRandomHex(12)
	password := token() + "1aA!"
	policy := memberPolicy{
		Status: 1, Permissions: map[string][]string{"/": {"list"}, "/Inbox": {"list", "upload", "rename", "delete"}},
		Mounts:  []memberMount{{Name: folder.ID, Path: "/Inbox", Quota: folder.GiB << 30}},
		Filters: memberFilters{Web: []string{"shares-disabled"}, Expiry: 7},
	}
	if grouped {
		policy.Permissions["/Inbox"] = append(policy.Permissions["/Inbox"], "create_dirs")
	}
	b, e := memberBody(user, policy, nil)
	if e != nil {
		return credentials{}, e
	}
	b["password"] = password
	b["description"] = "Temporary Space inbox writer"
	b["home_dir"] = "/srv/sftpgo/data/drop-homes"
	b["expiration_date"] = time.Now().Add(2 * time.Hour).UnixMilli()
	if e = a.request("POST", "/users", b, nil, false); e != nil {
		return credentials{}, e
	}
	return credentials{u: user, p: password}, nil
}

func (s *dropStore) publish(link dropLink, folder memberSpace, id, name string, size int64) {
	defer func() { <-s.workers }()
	state := "failed"
	defer func() {
		lane := s.lane(id)
		lane.Lock()
		defer lane.Unlock()
		if _, e := s.db.Exec("UPDATE jobs SET state=?,updated=?,name='' WHERE id=?", state, time.Now().UnixMilli(), id); e != nil {
			log.Print("Space: inbox receipt unavailable")
			return
		}
		if e := os.Remove(s.file(id)); e != nil && !os.IsNotExist(e) {
			log.Print("Space: inbox staging cleanup pending")
		}
	}()
	// An owner can stop admission even while a large body is being staged.
	if _, _, e := s.lookup(link.id); e != nil {
		return
	}
	a, e := memberLogin()
	if e != nil {
		log.Print("Space: inbox backend unavailable")
		return
	}
	defer a.logout()
	if _, e = a.folder(folder.ID); e != nil {
		return
	}
	c, e := dropGuest(a, folder, link.grouped)
	if e != nil {
		log.Print("Space: inbox writer unavailable")
		return
	}
	defer func() {
		if e := a.request("DELETE", "/users/"+c.u, nil, nil, true); e != nil {
			// An admin token can expire during a large upload.
			b, err := memberLogin()
			if err == nil {
				defer b.logout()
				err = b.request("DELETE", "/users/"+c.u, nil, nil, true)
			}
			if err != nil {
				log.Print("Space: temporary inbox account will expire")
			}
		}
	}()
	file, e := os.Open(s.file(id))
	if e != nil {
		return
	}
	defer file.Close()
	ctx, cancel := context.WithTimeout(context.Background(), 90*time.Minute)
	defer cancel()
	r := (&http.Request{Header: make(http.Header), ContentLength: size, RemoteAddr: "127.0.0.1:0"}).WithContext(ctx)
	base := "/" + folder.Name
	if strings.HasPrefix(link.workspace, "/") {
		base = link.workspace
	}
	mount := "/Inbox" + strings.TrimPrefix(base, "/"+folder.Name)
	tmp := mount + "/.space-" + token() + ".part"
	if link.grouped {
		var label string
		if err := s.db.QueryRow("SELECT label FROM senders WHERE job=?", id).Scan(&label); err != nil || !validPath("/"+label, false) || strings.Contains(label, "/") || label == "" {
			return
		}
		base += "/" + label
		mount += "/" + label
	}
	leaf := memberRandomHex(8) + " · " + name
	dest := mount + "/" + leaf
	real := base + "/" + leaf
	if !validPath(real, true) || !validPath(dest, true) {
		return
	}
	// Reserve a random sibling, then atomically move it without replacing anything.
	res, e := davRequest(r, c, "PUT", tmp, io.NewSectionReader(file, 0, size), map[string]string{"Content-Type": "application/octet-stream"})
	if e != nil {
		log.Print("Space: inbox write failed")
		return
	}
	res.Body.Close()
	moved := false
	defer func() {
		if !moved {
			timeout, stop := context.WithTimeout(context.Background(), 20*time.Second)
			defer stop()
			mutate(r.WithContext(timeout), c, "DELETE", tmp, "")
		}
	}()
	lockTarget := real
	if link.grouped {
		lockTarget = base
	}
	unlock, e := lockPaths(ctx, false, lockTarget)
	if e != nil {
		return
	}
	defer unlock()
	s.commit.RLock()
	defer s.commit.RUnlock()
	_, current, e := s.lookup(link.id)
	if e != nil || current.Name != folder.Name || current.ID != folder.ID {
		return
	}
	if historyJournal == nil {
		return
	}
	if link.grouped {
		if err := mutate(r, c, "MKCOL", mount, ""); err != nil {
			existing, err := findFiles(r, c, mount, true)
			if err != nil || len(existing) != 1 || !existing[0].Dir {
				return
			}
		}
	}
	v := &historyRow{User: "Гость", Action: "create", Path: real, Size: size, space: folder.ID}
	if e = historyJournal.stage(v); e != nil {
		return
	}
	defer func() { historyJournal.finish(v, moved, false) }()
	if e = mutate(r, c, "MOVE", tmp, dest); e != nil {
		log.Print("Space: inbox publication failed")
		return
	}
	moved = true
	state = "done"
	changed()
}
