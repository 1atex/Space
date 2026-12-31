package transfer

import (
	"context"
	"crypto/sha256"
	"io"
	"net/http"
	"net/url"
	"os"
	"path"
	"time"
)

// A worker retains the caller's Authorization header only until this attempt
// ends. After a restart a fresh authenticated finish resumes publication.
func (g *gateway) publish(j *job, v receipt, auth string) {
	s := g.store
	defer func() { <-s.queue }()
	s.workers <- struct{}{}
	defer func() { <-s.workers }()
	ctx, cancel := context.WithTimeout(context.Background(), 6*time.Hour)
	defer cancel()

	code := g.publishOne(ctx, j, v, auth)
	if code == http.StatusPreconditionFailed && v.OriginalPath == "" && (v.KeepBoth || v.Base != "" && v.Overwrite) {
		// Retarget the same durable bytes, never re-upload them from the client.
		// The receipt is rebound before performing any second publication.
		v.OriginalPath = v.Path
		v.Path = conflictName(v.Path, v.Temp)
		v.Overwrite = false
		v.Publishing = false
		if !validBinding(v) || s.persist(v) != nil {
			code = 507
		} else {
			j.mu.Lock()
			j.state = v
			j.mu.Unlock()
			code = g.publishOne(ctx, j, v, auth)
		}
	}
	j.mu.Lock()
	defer j.mu.Unlock()
	defer func() { j.busy = false }()
	if code != 204 {
		j.failure = code
		return
	}
	v.Done = true
	v.ETag = j.state.ETag
	v.Publishing = false
	v.Updated = time.Now().Unix()
	if s.persist(v) != nil {
		j.failure = 507
		return // retain all local bytes for reconciliation
	}
	j.state = v
	s.retire(j, false)
	if g.changed != nil {
		g.changed()
	}
}

func (g *gateway) publishOne(ctx context.Context, j *job, v receipt, auth string) int {
	if code := g.check(ctx, v.Path, auth); code != 204 {
		return code
	}
	if code := g.allowed(v.User, v.Path, 0, true); code != 200 {
		return code
	}
	// An earlier attempt may have completed DAV publication but lost its HTTP
	// response or crashed before recording success. Never commit blindly twice.
	if v.Publishing {
		end := func(bool) {}
		if g.onRecovery != nil {
			var err error
			end, err = g.onRecovery(ctx, v.User, v.Path, v.ID)
			if err != nil {
				return 503
			}
		}
		match := g.matches(ctx, v, auth)
		if match && g.onRecovery != nil {
			g.stamp(ctx, j, v, auth)
		}
		end(match)
		if match {
			return 204
		}
	}
	old, code := g.oldSize(ctx, v.Path, auth, v.Overwrite)
	if code != 200 {
		return code
	}
	if code = g.allowed(v.User, v.Path, max(0, v.Offset-old), true); code != 200 {
		return code
	}
	if available(g.store.dir) < reserve+v.Offset {
		return 507
	}
	f, err := os.Open(g.store.file(v.ID, ".part"))
	if err != nil {
		return 500
	}
	defer f.Close()
	if !v.Publishing {
		v.Publishing = true
		if g.store.persist(v) != nil {
			return 507
		}
		j.mu.Lock()
		j.state = v
		j.mu.Unlock()
	}
	dst := v.Path
	if !v.Overwrite {
		// SFTPGo's MOVE handles Overwrite:F. Its PUT alone does not guarantee
		// If-None-Match:*, so create-only uploads go through a random sibling.
		dst = path.Join(path.Dir(v.Path), ".space-"+v.Temp+".part")
	}
	var body io.Reader = http.NoBody
	if v.Offset > 0 {
		body = io.NewSectionReader(f, 0, v.Offset)
	}
	put := g.davRequest(ctx, "PUT", dst, auth, body)
	put.ContentLength = v.Offset
	put.Header.Set("Content-Type", "application/octet-stream")
	if v.Overwrite {
		return g.commit(ctx, j, v, auth, put)
	}
	if code = g.upstream(put); code != 204 {
		return code
	}
	move := g.davRequest(ctx, "MOVE", dst, auth, nil)
	move.Header.Set("Destination", g.origin+(&url.URL{Path: v.Path}).EscapedPath())
	move.Header.Set("Overwrite", "F")
	code = g.commit(ctx, j, v, auth, move)
	if code != 204 {
		cleanup, stop := context.WithTimeout(context.Background(), 20*time.Second)
		defer stop()
		g.upstream(g.davRequest(cleanup, "DELETE", dst, auth, nil))
	}
	return code
}

func (g *gateway) matches(ctx context.Context, v receipt, auth string) bool {
	response, err := g.http.Do(g.davRequest(ctx, "GET", v.Path, auth, nil))
	if err != nil {
		return false
	}
	defer response.Body.Close()
	if response.StatusCode != 200 || response.ContentLength != v.Offset {
		return false
	}
	f, err := os.Open(g.store.file(v.ID, ".part"))
	if err != nil {
		return false
	}
	defer f.Close()
	a, b := sha256.New(), sha256.New()
	if n, e := io.Copy(a, response.Body); e != nil || n != v.Offset {
		return false
	}
	if n, e := io.Copy(b, f); e != nil || n != v.Offset {
		return false
	}
	return string(a.Sum(nil)) == string(b.Sum(nil))
}
