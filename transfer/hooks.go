package transfer

import (
	"context"
	"net/http"
	"time"
)

// Publisher lets the hosting portal serialize the final DAV operation with
// trash/history and version-specific links. No callbacks are persisted.
type Publisher interface {
	SetPublishHook(func(context.Context, string, string, string, string, bool, int64) (func(bool), int))
}

func (g *gateway) SetPublishHook(fn func(context.Context, string, string, string, string, bool, int64) (func(bool), int)) {
	g.beginPublish = fn
}

func (g *gateway) begin(ctx context.Context, user, p, auth, id string, overwrite bool, total int64) (func(bool), int) {
	if g.beginPublish == nil {
		return func(bool) {}, 200
	}
	return g.beginPublish(ctx, user, p, auth, id, overwrite, total)
}

// Observer exposes only progress for the exact user/path/session triple.
// Never return a staged path, private header or the bytes of a partial file.
type Observer interface {
	Progress(user, p, id string) Progress
	SetCancelHook(func(user, id string) error)
	SetRecoveryHook(func(context.Context, string, string, string) (func(bool), error))
}
type Progress struct {
	Found, Mismatch, Publishing, Done bool
	Offset, Total                     int64
	ETag                              string
}

func (g *gateway) SetCancelHook(fn func(string, string) error) { g.onCancel = fn }
func (g *gateway) SetRecoveryHook(fn func(context.Context, string, string, string) (func(bool), error)) {
	g.onRecovery = fn
}
func (g *gateway) Progress(user, p, id string) Progress {
	if !sessionID.MatchString(id) || g.store == nil {
		return Progress{}
	}
	j := g.store.lookup(id)
	if j == nil {
		return Progress{}
	}
	j.mu.Lock()
	defer j.mu.Unlock()
	if j.removed {
		return Progress{}
	}
	v := j.state
	if v.User != user || v.Path != p {
		return Progress{Mismatch: true}
	}
	return Progress{Found: true, Offset: v.Offset, Total: v.Total, Publishing: v.Publishing, Done: v.Done, ETag: v.ETag}
}

// For create-only uploads the bulk PUT runs outside the namespace lock.
// Hold it only for MOVE and the final identity check. Overwriting PUTs must
// keep the lock for the whole write to preserve their previous version.
func (g *gateway) commit(ctx context.Context, j *job, v receipt, auth string, req *http.Request) (code int) {
	if v.Base != "" && v.Overwrite {
		ctx = context.WithValue(ctx, baseKey{}, v.Base)
	}
	end, status := g.begin(ctx, v.User, v.Path, auth, v.ID, v.Overwrite, v.Offset)
	if status != 200 {
		return status
	}
	defer func() { end(code == 204) }()
	code = g.upstream(req)
	if code == 204 && g.onCancel != nil {
		g.stamp(ctx, j, v, auth)
	}
	return code
}
func (g *gateway) stamp(ctx context.Context, j *job, v receipt, auth string) {
	ctx, cancel := context.WithTimeout(ctx, 10*time.Second)
	defer cancel()
	res, err := g.http.Do(g.davRequest(ctx, "HEAD", v.Path, auth, nil))
	if err != nil {
		return
	}
	defer res.Body.Close()
	if res.StatusCode != 200 || res.ContentLength != v.Offset {
		return
	}
	j.mu.Lock()
	j.state.ETag = res.Header.Get("ETag")
	j.mu.Unlock()
}
