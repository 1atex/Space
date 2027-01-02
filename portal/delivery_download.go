package main

import (
	"encoding/json"
	"mime"
	"net/http"
	"os"
	"slices"
	"strconv"
	"strings"
	"time"
)

// Count a resumed byte only once. A suffix alone is never a full receipt.
type deliverySpan struct{ Start, End int64 }

func mergeDeliverySpans(spans []deliverySpan, next deliverySpan) ([]deliverySpan, int64) {
	spans = append(spans, next)
	slices.SortFunc(spans, func(a, b deliverySpan) int {
		if a.Start < b.Start {
			return -1
		}
		if a.Start > b.Start {
			return 1
		}
		return 0
	})
	out := spans[:0]
	var total int64
	for _, span := range spans {
		n := len(out)
		if n == 0 || out[n-1].End < span.Start {
			out = append(out, span)
			total += span.End - span.Start
			continue
		}
		if span.End > out[n-1].End {
			total += span.End - out[n-1].End
			out[n-1].End = span.End
		}
	}
	return out, total
}
func (s *deliveryStore) progress(v deliveryItem, u string, start, end int64) {
	if start < 0 || end <= start || end > v.Size || u == v.Sender {
		return
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	var encoded string
	if s.db.QueryRow("SELECT spans FROM recipients WHERE username=? AND id=? AND downloaded=0", u, v.ID).Scan(&encoded) != nil {
		return
	}
	var spans []deliverySpan
	if json.Unmarshal([]byte(encoded), &spans) != nil {
		return
	}
	spans, total := mergeDeliverySpans(spans, deliverySpan{start, end})
	if len(spans) > 512 {
		return
	}
	var done int64
	if total == v.Size {
		done = time.Now().UnixMilli()
	}
	b, err := json.Marshal(spans)
	if err != nil {
		return
	}
	res, err := s.db.Exec(`UPDATE recipients SET spans=?,transferred=?,downloaded=? WHERE username=? AND id=? AND downloaded=0 AND EXISTS(SELECT 1 FROM packages WHERE id=? AND status='ready' AND expires>?)`, string(b), total, done, u, v.ID, v.ID, time.Now().UnixMilli())
	if err == nil && done != 0 {
		if n, _ := res.RowsAffected(); n == 1 {
			changed()
		}
	}
}

type deliveryWriter struct {
	http.ResponseWriter
	store                         *deliveryStore
	item                          deliveryItem
	user                          string
	manifest                      bool
	position, checkpoint, checked int64
	last                          time.Time
	valid                         bool
}

func (w *deliveryWriter) WriteHeader(status int) {
	switch status {
	case http.StatusOK:
		w.valid = true
	case http.StatusPartialContent:
		offset, _, ok := strings.Cut(strings.TrimPrefix(w.Header().Get("Content-Range"), "bytes "), "-")
		n, err := strconv.ParseInt(offset, 10, 64)
		if ok && err == nil {

			w.position = n
			w.checkpoint = n
			w.checked = n
			w.valid = true
		}
	}
	w.ResponseWriter.WriteHeader(status)
}
func (w *deliveryWriter) save() {
	if w.valid && !w.manifest && w.position > w.checkpoint {
		w.store.progress(w.item, w.user, w.checkpoint, w.position)
		w.checkpoint = w.position
	}
}
func (w *deliveryWriter) Write(b []byte) (int, error) {
	if !w.valid {
		return w.ResponseWriter.Write(b)
	}
	now := time.Now()
	if now.UnixMilli() >= w.item.Expires {
		return 0, deliveryGone
	}
	if w.position-w.checked >= 4<<20 || now.Sub(w.last) >= time.Second {
		cfg, err := memberReadConfig()
		if err != nil || !w.item.granted(cfg, w.user) {
			return 0, denied
		}
		var status string
		if w.store.db.QueryRow("SELECT status FROM packages WHERE id=? AND NOT EXISTS(SELECT 1 FROM withdrawals WHERE id=? AND username=?)", w.item.ID, w.item.ID, w.user).Scan(&status) != nil || status != "ready" {
			return 0, deliveryGone
		}
		w.last = now
		w.checked = w.position
	}
	n, err := w.ResponseWriter.Write(b)
	w.position += int64(n)
	if w.position-w.checkpoint >= 32<<20 {
		w.save()
	}
	return n, err
}

func (s *deliveryStore) serve(w http.ResponseWriter, r *http.Request, c credentials, manifest bool) error {
	select {
	case deliveryReaders <- struct{}{}:
		defer func() { <-deliveryReaders }()
	default:
		return slow
	}
	v, err := s.lookup(c.u, r.URL.Query().Get("id"))
	if err != nil {
		return err
	}
	if v.Status != "ready" {
		return deliveryGone
	}
	ext, typ := ".zip", "application/zip"
	if manifest {
		ext, typ = ".json", "application/json"
	}
	if len(r.Header.Values("Range")) > 1 || strings.Contains(r.Header.Get("Range"), ",") || len(r.Header.Get("Range")) > 80 {
		return bad
	}
	file, err := os.Open(s.file(v.ID, ext))
	if err != nil {
		return deliveryGone
	}
	defer file.Close()
	info, err := file.Stat()
	if err != nil || !info.Mode().IsRegular() || !manifest && info.Size() != v.Size {
		return deliveryGone
	}
	w.Header().Set("Content-Type", typ)
	w.Header().Set("Content-Disposition", mime.FormatMediaType("attachment", map[string]string{"filename": v.Name + ext}))
	if !manifest {
		w.Header().Set("ETag", strconv.Quote(v.SHA256))
	}
	output := &deliveryWriter{ResponseWriter: w, store: s, item: v, user: c.u, manifest: manifest}
	http.ServeContent(output, r, v.Name+ext, time.UnixMilli(v.Created), file)
	output.save()
	return nil
}
