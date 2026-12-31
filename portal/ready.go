package main

import (
	"context"
	"database/sql"
	"encoding/json"
	"errors"
	"io"
	"math"
	"net/http"
	"path"
	"regexp"
	"slices"
	"strconv"
	"strings"
	"time"
)

const readyNotice = 32

var readyJobs = make(chan struct{}, 4)
var readyID = regexp.MustCompile("^[0-9a-f]{32}$")

type readyFile struct {
	Path    string
	Size    *int64
	ETag    string
	Session string
}

type readyBatch struct {
	ID, Path      string
	Members, Dirs []string
	Files         []readyFile
}

// Bound the number of decoded elements even if an 8 MiB request contains
// millions of empty objects. Only authenticated requests reach this decoder.
func readyList[T any](d *json.Decoder, dst *[]T, max int) error {
	if t, err := d.Token(); err != nil || t != json.Delim('[') {
		return bad
	}
	*dst = []T{}
	for d.More() {
		var v T
		if len(*dst) >= max || d.Decode(&v) != nil {
			return bad
		}
		*dst = append(*dst, v)
	}
	if t, err := d.Token(); err != nil || t != json.Delim(']') {
		return bad
	}
	return nil
}

func (b *readyBatch) decode(body io.Reader) error {
	d := json.NewDecoder(body)
	d.DisallowUnknownFields()
	if t, err := d.Token(); err != nil || t != json.Delim('{') {
		return bad
	}
	fields := map[string]bool{}
	for d.More() {
		key, err := d.Token()
		s, ok := key.(string)
		if err != nil || !ok || fields[s] {
			return bad
		}
		fields[s] = true
		switch s {
		case "id":
			err = d.Decode(&b.ID)
		case "path":
			err = d.Decode(&b.Path)
		case "members":
			err = readyList(d, &b.Members, 200)
		case "dirs":
			err = readyList(d, &b.Dirs, 1024)
		case "files":
			err = readyList(d, &b.Files, 10000)
		default:
			return bad
		}
		if err != nil {
			return bad
		}
	}
	if t, err := d.Token(); err != nil || t != json.Delim('}') || d.Decode(new(any)) != io.EOF {
		return bad
	}
	if !validPath(b.Path, false) || b.Path == "/" || liveHidden(b.Path) {
		return bad
	}
	return nil
}

func (b *readyBatch) access(sender string) (string, []string, error) {
	cfg, err := memberReadConfig()
	if err != nil {
		return "", nil, err
	}
	for _, f := range cfg.Spaces {
		if f.Name != liveRoot(b.Path) || cfg.users[sender][f.ID] != "write" {
			continue
		}
		for _, user := range b.Members {
			if user == sender || cfg.users[user][f.ID] == "" {
				return "", nil, denied
			}
		}
		people := []string{}
		if len(b.Members) == 0 {
			for user, grants := range cfg.users {
				if user != sender && grants[f.ID] != "" {
					people = append(people, user)
				}
			}
			slices.Sort(people)
		}
		return f.ID, people, nil
	}
	return "", nil, denied
}

func (b *readyBatch) validate() (int64, error) {
	if !readyID.MatchString(b.ID) || len(b.Members) == 0 || b.Files == nil {
		return 0, bad
	}
	slices.Sort(b.Members)
	for i, user := range b.Members {
		if !loginRE.MatchString(user) || i > 0 && user == b.Members[i-1] {
			return 0, bad
		}
	}
	slices.Sort(b.Dirs)
	slices.SortFunc(b.Files, func(a, c readyFile) int { return strings.Compare(a.Path, c.Path) })
	seen := make(map[string]bool, len(b.Files)+len(b.Dirs))
	add := func(p string) bool {
		if seen[p] || !validPath(p, true) || !strings.HasPrefix(p, b.Path+"/") || liveHidden(p) {
			return false
		}
		seen[p] = true
		return true
	}
	for _, dir := range b.Dirs {
		if !add(dir) {
			return 0, bad
		}
	}
	var total int64
	for _, f := range b.Files {
		if !add(f.Path) || f.Size == nil || *f.Size < 0 || *f.Size > math.MaxInt64-total {
			return 0, bad
		}
		if f.Session == "" {
			if !strongTag(f.ETag) {
				return 0, bad
			}
		} else if f.ETag != "" || !quickSession.MatchString(f.Session) {
			return 0, bad
		}
		total += *f.Size
	}
	return total, nil
}

func readyConflict(r *http.Request, p string) problem {
	if english(r) {
		return problem{409, "File or folder has changed or is not ready yet: " + p}
	}
	return problem{409, "Файл или папка изменились либо ещё не готовы: " + p}
}

// A manifest describes selected versions, not every child currently on disk.
// Additional files created after the user chose the batch are ignored.
func (b *readyBatch) verify(r *http.Request, c credentials) error {
	parents := make(map[string]map[string]*readyFile)
	add := func(p string, f *readyFile) {
		parent := path.Dir(p)
		if parents[parent] == nil {
			parents[parent] = map[string]*readyFile{}
		}
		parents[parent][p] = f
	}
	for _, dir := range b.Dirs {
		add(dir, nil)
	}
	for i := range b.Files {
		f := &b.Files[i]
		if f.Session != "" {
			if quick == nil || quick.source == nil {
				return upstreamError(502)
			}
			v := quick.source.Progress(c.u, f.Path, f.Session)
			if !v.Found || !v.Done || v.Mismatch || v.Offset != *f.Size || !strongTag(v.ETag) {
				return readyConflict(r, f.Path)
			}
			f.ETag = v.ETag
		}
		add(f.Path, f)
	}
	if len(parents) > 1025 {
		return bad
	}
	empty := len(parents) == 0
	if empty {
		parents[b.Path] = map[string]*readyFile{b.Path: nil}
	}
	for dir, expected := range parents {
		_, err := readDAVItems(r, c, dir, empty, true, func(p string, v fileItem, tag string) {
			f, ok := expected[p]
			if !ok {
				return
			}
			if f == nil && v.Dir || f != nil && !v.Dir && *f.Size == v.Size && tag == f.ETag {
				delete(expected, p)
			}
		})
		if err != nil {
			if e, ok := err.(problem); ok && (e.code == 404 || e.code == 409) {
				return readyConflict(r, dir)
			}
			return err
		}
		for p := range expected {
			return readyConflict(r, p)
		}
	}
	return nil
}

func (b *readyBatch) sent(r *http.Request, sender, digest string) (bool, error) {
	var old string
	err := noticeDB.QueryRowContext(r.Context(), "SELECT digest FROM ready_receipts WHERE sender=? AND batch=?", sender, b.ID).Scan(&old)
	if errors.Is(err, sql.ErrNoRows) {
		return false, nil
	}
	if err != nil {
		return false, err
	}
	if old != digest {
		return false, readyConflict(r, b.Path)
	}
	return true, nil
}

func (b *readyBatch) deliver(r *http.Request, sender, scope, digest string) error {
	// Do not keep membership locked while DAV is reading large directories.
	memberMutex.Lock()
	defer memberMutex.Unlock()
	grantSync.Lock()
	defer grantSync.Unlock()
	id, _, err := b.access(sender)
	if err != nil {
		return err
	}
	if id != scope {
		return denied
	}
	if ok, err := b.sent(r, sender, digest); ok || err != nil {
		return err
	}
	tx, err := noticeDB.BeginTx(r.Context(), nil)
	if err != nil {
		return err
	}
	defer tx.Rollback()
	now := time.Now().UnixMilli()
	if _, err = tx.Exec("INSERT INTO ready_receipts(sender,batch,digest,at) VALUES(?,?,?,?)", sender, b.ID, digest, now); err != nil {
		return err
	}
	title := "Папка готова · " + sender
	detail := path.Base(b.Path) + " · " + strconv.Itoa(len(b.Files))
	for _, user := range b.Members {
		result, err := tx.Exec(`INSERT INTO notices(at,kind,recipient,space,actor,title,detail,path)
 SELECT ?,?,login,space,?,?,?,? FROM notice_grants WHERE login=? AND space=?`,
			now, readyNotice, sender, title, detail, b.Path, user, scope)
		if err != nil {
			return err
		}
		if n, err := result.RowsAffected(); err != nil || n != 1 {
			return upstreamError(502)
		}
	}
	return tx.Commit()
}

func (b *readyBatch) publish(r *http.Request, c credentials, scope string) error {
	data, err := json.Marshal(b)
	if err != nil {
		return err
	}
	digest := liveDigest(data)
	if ok, err := b.sent(r, c.u, digest); ok || err != nil {
		return err
	}
	ctx, cancel := context.WithTimeout(r.Context(), 22*time.Second)
	defer cancel()
	r = r.WithContext(ctx)
	unlock, err := historyReadLock(ctx, b.Path)
	if err != nil {
		return err
	}
	defer unlock()
	if err = b.verify(r, c); err != nil {
		return err
	}
	return b.deliver(r, c.u, scope, digest)
}

func readyAPI(w http.ResponseWriter, r *http.Request, c credentials, op string) error {
	if noticeDB == nil {
		return upstreamError(502)
	}
	if limited(op+":"+c.u, 30) {
		return slow
	}
	var limit int64 = 32768
	if op == "ready-folder" {
		limit = 8 << 20
		select {
		case readyJobs <- struct{}{}:
			defer func() { <-readyJobs }()
		default:
			return slow
		}
	}
	if r.ContentLength > limit {
		return upstreamError(413)
	}
	var b readyBatch
	if err := b.decode(http.MaxBytesReader(w, r.Body, limit)); err != nil {
		return err
	}
	scope, people, err := b.access(c.u)
	if err != nil {
		return err
	}
	w.Header().Set("Cache-Control", "private, no-store")
	if op == "ready-people" {
		if b.ID != "" || b.Files != nil || b.Dirs != nil || b.Members != nil {
			return bad
		}
		respond(w, 200, map[string]any{"members": people})
		return nil
	}
	total, err := b.validate()
	if err != nil {
		return err
	}
	if err = b.publish(r, c, scope); err != nil {
		return err
	}
	respond(w, 200, map[string]any{"ok": true, "count": len(b.Files), "bytes": total, "recipients": len(b.Members)})
	return nil
}
