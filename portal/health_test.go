package main

import (
	"net/http"
	"net/http/httptest"
	"testing"
	"time"
)

func TestTrafficWindows(t *testing.T) {
	var counters trafficLog
	now := time.Unix(600, 0)
	for _, code := range []int{200, 401, 404, 429, 500, 502, 507} {
		counters.record(now, code)
	}
	if n, e := counters.totals(now); n != 7 || e != 3 {
		t.Fatal(n, e)
	}
	if n, e := counters.totals(now.Add(5 * time.Minute)); n != 0 || e != 0 {
		t.Fatal(n, e)
	}
	_, h := updateFixture(t)
	releaseRequest(t, monitorPortal(h), httptest.NewRequest(http.MethodGet, "/_space/api/server-health", nil), 401)
}
func TestHealthProgress(t *testing.T) {
	old := live
	live = newLive()
	defer func() { live = old }()
	live.uploads["sample"] = liveItem{At: time.Now().UnixMilli(), Done: 10, Total: 19}
	live.uploads["expired"] = liveItem{At: time.Now().Add(-time.Hour).UnixMilli(), Done: 51, Total: 120}
	s := healthSnapshot(accountInfo{Folders: []folderInfo{{QuotaBytes: 70, UsedBytes: 10}, {QuotaBytes: 20, UsedBytes: 3}}})
	if s.Uploads != 1 || s.Planned != 19 || s.Done != 10 || s.Used != 13 || s.Quota != 90 {
		t.Fatal(s)
	}
}
