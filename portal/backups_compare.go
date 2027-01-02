package main

import (
	"bufio"
	"context"
	"crypto/sha256"
	"database/sql"
	"encoding/hex"
	"encoding/json"
	"io"
	"net/http"
	"os"
	"path"
	"strings"
	"unicode/utf8"
)

type treeEntry struct {
	backupItem
	Offset int64  `json:"offset"`
	SHA256 string `json:"sha256"`
}

func openTreeFile(name string, limit int64) (*os.File, error) {
	info, e := os.Lstat(name)
	if e != nil || !info.Mode().IsRegular() || info.Size() > limit {
		return nil, treeInvalid
	}
	f, e := os.Open(name)
	if e != nil {
		return nil, e
	}
	if current, e := f.Stat(); e != nil || !os.SameFile(info, current) || current.Size() != info.Size() {
		f.Close()
		return nil, treeInvalid
	}
	return f, nil
}

// Keep large trees and sorted change pages in a per-job index instead of
// retaining a second in-memory directory tree for every open preview.
func (j *backupJob) indexTree(ctx context.Context, db *sql.DB, response backupResponse) (string, error) {
	if response.RootID != j.root || response.Path != j.Path || !snapshotID.MatchString(response.ManifestSHA256) || response.Size < 0 || response.Files < 0 || response.Dirs < 0 {
		return "", treeInvalid
	}
	if response.Files > treeLimit || response.Dirs > treeLimit || response.Files+response.Dirs > treeLimit {
		return "", treeMany
	}
	if response.Size > treeBytes {
		return "", treeError("tree_large")
	}
	f, e := openTreeFile(j.file(".manifest"), treeManifest)
	if e != nil {
		return "", e
	}
	defer f.Close()
	tx, e := db.BeginTx(ctx, nil)
	if e != nil {
		return "", e
	}
	defer tx.Rollback()
	_, e = tx.Exec(`CREATE TABLE items(
 p TEXT PRIMARY KEY, parent TEXT NOT NULL, folded TEXT UNIQUE,
 dir INTEGER NOT NULL, n INTEGER NOT NULL, mtime INTEGER NOT NULL,
 off INTEGER NOT NULL, digest TEXT NOT NULL, kind INTEGER NOT NULL DEFAULT 0)`)
	if e != nil {
		return "", e
	}
	stmt, e := tx.Prepare("INSERT INTO items(p,parent,folded,dir,n,mtime,off,digest) VALUES(?,?,?,?,?,?,?,?)")
	if e != nil {
		return "", e
	}
	defer stmt.Close()
	digest := sha256.New()
	scanner := bufio.NewScanner(io.TeeReader(f, digest))
	dst := j.destination()
	if !validBackupPath(dst) {
		return "", treeInvalid
	}
	var size int64
	files, dirs := 0, 0
	for scanner.Scan() {
		if e = ctx.Err(); e != nil {
			return "", e
		}
		var v treeEntry
		if !utf8.Valid(scanner.Bytes()) || json.Unmarshal(scanner.Bytes(), &v) != nil || !validBackupPath(v.Path) || !strings.HasPrefix(v.Path, j.Path+"/") || v.Size < 0 || v.Size > treeBytes-size {
			return "", treeInvalid
		}
		if files+dirs >= treeLimit || strings.Count(v.Path[len(j.Path):], "/") > 128 {
			return "", treeMany
		}
		// The longer restored path and a temporary upload sibling must
		// both fit before the owner confirms publication.
		target := dst + v.Path[len(j.Path):]
		if !validBackupPath(target) || !v.Dir && len(path.Dir(target))+len("/.space-.part")+64 > 4096 {
			return "", treeInvalid
		}
		if v.Dir {
			if v.Size != 0 {
				return "", treeInvalid
			}
			dirs++
		} else {
			if j.Action == "restore-tree" && (!snapshotID.MatchString(v.SHA256) || v.Offset < 0 || v.Offset > response.Size-v.Size) {
				return "", treeInvalid
			}
			size += v.Size
			files++
		}
		if _, e = stmt.Exec(v.Path, path.Dir(v.Path), strings.ToLower(v.Path), v.Dir, v.Size, v.Modified, v.Offset, v.SHA256); e != nil {
			return "", treeInvalid
		}
	}
	if e = scanner.Err(); e != nil {
		return "", e
	}
	if size != response.Size || files != response.Files || dirs != response.Dirs || hex.EncodeToString(digest.Sum(nil)) != response.ManifestSHA256 {
		return "", treeInvalid
	}
	var orphan int
	if e = tx.QueryRow("SELECT EXISTS(SELECT 1 FROM items a WHERE a.parent!=? AND NOT EXISTS(SELECT 1 FROM items b WHERE b.p=a.parent AND b.dir=1))", j.Path).Scan(&orphan); e != nil {
		return "", e
	}
	if orphan != 0 {
		return "", treeInvalid
	}
	if j.Action == "restore-tree" {
		rows, e := tx.Query("SELECT off,n FROM items WHERE dir=0 AND n>0 ORDER BY off")
		if e != nil {
			return "", e
		}
		var next int64
		for rows.Next() {
			var offset, n int64
			if e = rows.Scan(&offset, &n); e != nil || offset != next {
				rows.Close()
				return "", treeInvalid
			}
			next += n
		}
		if e = rows.Err(); e != nil {
			return "", e
		}
		if next != size {
			return "", treeInvalid
		}
	}
	// Preview and extraction may enumerate files in different orders.
	rows, e := tx.Query("SELECT p,dir,n,mtime FROM items ORDER BY p")
	if e != nil {
		return "", e
	}
	identity := sha256.New()
	enc := json.NewEncoder(identity)
	for rows.Next() {
		var v backupItem
		if e = rows.Scan(&v.Path, &v.Dir, &v.Size, &v.Modified); e != nil {
			rows.Close()
			return "", e
		}
		if e = enc.Encode(v); e != nil {
			rows.Close()
			return "", e
		}
	}
	if e = rows.Err(); e != nil {
		return "", e
	}
	return hex.EncodeToString(identity.Sum(nil)), tx.Commit()
}

func (j *backupJob) compareTree(r *http.Request, c credentials, response backupResponse) error {
	db, e := openTreeIndex(j, true)
	if e != nil {
		return e
	}
	defer db.Close()
	digest, e := j.indexTree(r.Context(), db, response)
	if e != nil {
		return e
	}
	summary := treeResult{State: "running", Path: j.Path, Files: response.Files, Dirs: response.Dirs, Size: response.Size}
	source, e := davItems(r, c, j.Path, true, true)
	if e != nil && !missing(e) {
		return e
	}
	if e == nil && source[0].Dir {
		if e = j.scanLiveTree(r, c, db); e != nil {
			return e
		}
	}
	if _, e = db.Exec("CREATE INDEX pages ON items(kind,p)"); e != nil {
		return e
	}
	if e = db.QueryRow("SELECT COUNT(*) FILTER(WHERE kind=0),COUNT(*) FILTER(WHERE kind=1), COUNT(*) FILTER(WHERE kind=2),COUNT(*) FILTER(WHERE kind=3) FROM items").Scan(&summary.Deleted, &summary.Modified, &summary.Added, &summary.Same); e != nil {
		return e
	}
	summary.Pages = max(1, (summary.Deleted+summary.Modified+summary.Added+summary.Same+treePage-1)/treePage)
	if summary.Available, e = j.treeQuota(c); e != nil {
		return e
	}
	summary.CanRestore = summary.Size <= summary.Available
	j.tree.mu.Lock()
	j.tree.digest = digest
	j.tree.status = summary
	j.tree.mu.Unlock()
	return nil
}

func (j *backupJob) scanLiveTree(r *http.Request, c credentials, db *sql.DB) error {
	tx, e := db.BeginTx(r.Context(), nil)
	if e != nil {
		return e
	}
	defer tx.Rollback()
	if _, e = tx.Exec("CREATE TABLE folders(p TEXT PRIMARY KEY)"); e != nil {
		return e
	}
	if _, e = tx.Exec("INSERT INTO folders VALUES(?)", j.Path); e != nil {
		return e
	}
	// Snapshot-only rows remain deleted. A matching timestamp and size are
	// metadata evidence only, not a byte-for-byte comparison.
	record, e := tx.Prepare(`INSERT INTO items(p,parent,folded,dir,n,mtime,off,digest,kind) VALUES(?,?,NULL,?,?,?,0,'',2)
 ON CONFLICT(p) DO UPDATE SET kind=CASE
 WHEN items.dir!=excluded.dir OR items.dir=0 AND (items.n!=excluded.n OR items.mtime/1000!=excluded.mtime/1000) THEN 1 ELSE 3 END`)
	if e != nil {
		return e
	}
	defer record.Close()
	seen, total := 0, 0
	var cursor int64
	for {
		var dir string
		e = tx.QueryRow("SELECT rowid,p FROM folders WHERE rowid>? ORDER BY rowid LIMIT 1", cursor).Scan(&cursor, &dir)
		if e == sql.ErrNoRows {
			break
		}
		if e != nil {
			return e
		}
		if !j.authorized(c) {
			return denied
		}
		items, e := davItems(r, c, dir, false, true)
		if e != nil {
			return e
		}
		for _, v := range items {
			p := dir + "/" + v.Name
			if !validBackupPath(p) {
				continue
			}
			seen++
			total += len(p)
			if seen > treeLimit || total > treeManifest || strings.Count(p[len(j.Path):], "/") > 128 {
				return treeMany
			}
			if v.Dir {
				if _, e = tx.Exec("INSERT INTO folders VALUES(?)", p); e != nil {
					return e
				}
			}
			if _, e = record.Exec(p, dir, v.Dir, v.Size, v.Modified); e != nil {
				return e
			}
		}
	}
	if _, e = tx.Exec("DROP TABLE folders"); e != nil {
		return e
	}
	return tx.Commit()
}
