package main

import (
	"encoding/json"
	"net/http"
	"os"
	"sync"
	"sync/atomic"
	"time"
)

// Per-process aggregates only, with no request paths or account identifiers.
type trafficMinute struct{ minute, requests, errors int64 }
type trafficLog struct {
	sync.Mutex
	minutes [6]trafficMinute
	active  atomic.Int64
}

var traffic trafficLog
var portalStarted = time.Now()

type statusRecorder struct {
	http.ResponseWriter
	code int
}

func (w *statusRecorder) Unwrap() http.ResponseWriter { return w.ResponseWriter }
func (w *statusRecorder) WriteHeader(n int) {
	if n >= 200 && w.code == 0 {
		w.code = n
	}
	w.ResponseWriter.WriteHeader(n)
}
func (w *statusRecorder) Write(p []byte) (int, error) {
	if w.code == 0 {
		w.code = 200
	}
	return w.ResponseWriter.Write(p)
}
func (t *trafficLog) record(now time.Time, code int) {
	m := now.Unix() / 60
	t.Lock()
	defer t.Unlock()
	b := &t.minutes[m%6]
	if b.minute != m {
		*b = trafficMinute{minute: m}
	}
	b.requests++
	if code >= 500 {
		b.errors++
	}
}
func (t *trafficLog) totals(now time.Time) (int64, int64) {
	t.Lock()
	defer t.Unlock()
	var req, err int64
	for _, b := range t.minutes {
		if elapsed := now.Unix()/60 - b.minute; elapsed >= 0 && elapsed < 5 {
			req += b.requests
			err += b.errors
		}
	}
	return req, err
}
func monitorPortal(next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == apiPrefix+"events" || r.URL.Path == apiPrefix+"server-health" || r.Method == "HEAD" && r.URL.Path == "/space/" {
			next.ServeHTTP(w, r)
			return
		}
		traffic.active.Add(1)
		rec := &statusRecorder{ResponseWriter: w}
		defer func() { traffic.active.Add(-1); traffic.record(time.Now(), rec.code) }()
		next.ServeHTTP(rec, r)
	})
}

type localBackupReport struct {
	Verified int64 `json:"verified"`
	Bytes    int64 `json:"bytes"`
}

func lastLocalBackup(now time.Time) *localBackupReport {
	const file = "local-backup.json"
	info, err := os.Lstat(file)
	if err != nil || !info.Mode().IsRegular() || info.Size() > 1024 {
		return nil
	}
	b, err := os.ReadFile(file)
	var report localBackupReport
	if err != nil || json.Unmarshal(b, &report) != nil || report.Verified <= 0 || report.Verified > now.Unix() || report.Bytes <= 0 {
		return nil
	}
	return &report
}

type healthReport struct {
	LocalBackup *localBackupReport `json:"localBackup,omitempty"`
	MFA         bool               `json:"mfaAvailable"`
	History     bool               `json:"historyAvailable"`
	Version     string             `json:"version"`
	Uptime      int64              `json:"uptime"`
	Online      int                `json:"online"`
	Active      int64              `json:"active"`
	Uploads     int                `json:"uploads"`
	Done        int64              `json:"done"`
	Planned     int64              `json:"planned"`
	Drops       int                `json:"drops"`
	Requests    int64              `json:"requests"`
	Errors      int64              `json:"errors"`
	Used        int64              `json:"used"`
	Quota       int64              `json:"quota"`
	Free        int64              `json:"free"`
	Total       int64              `json:"total"`
	RSS         int64              `json:"rss"`
	CPU         int64              `json:"cpuMicros"`
}

func healthSnapshot(a accountInfo) healthReport {
	now := time.Now()
	v := healthReport{
		LocalBackup: lastLocalBackup(now), MFA: mfa != nil, History: historyJournal != nil,
		Version: serverVersion, Uptime: int64(now.Sub(portalStarted).Seconds()),
		Active: traffic.active.Load(), Drops: len(sendReads) + len(sendWrites),
	}
	v.Requests, v.Errors = traffic.totals(now)
	for _, f := range a.Folders {
		v.Used += f.UsedBytes
		v.Quota += f.QuotaBytes
	}
	live.Lock()
	for _, p := range live.seen {
		if now.Sub(p.seen) < 85*time.Second {
			v.Online++
		}
	}
	for _, u := range live.uploads {
		if now.UnixMilli()-u.At < 45000 {
			v.Uploads++
			v.Done += u.Done
			v.Planned += u.Total
		}
	}
	live.Unlock()
	systemHealth(&v, env("SPACE_SPOOL", "/spool"))
	return v
}
