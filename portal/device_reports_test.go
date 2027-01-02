package main

import (
	"encoding/json"
	"strconv"
	"strings"
	"testing"
	"time"
)

func TestDeviceChannels(t *testing.T) {
	updateFixture(t)
	now := time.Now().Truncate(time.Millisecond)
	h := clientHeaders("1.0.0", 1)
	h.Set("X-Space-Update-Channel", "official")
	h.Set("X-Space-Update-State", "wave")
	h.Set("X-Space-Update-Version", "1.1.0")
	next := now.Add(time.Hour).UnixMilli()
	h.Set("X-Space-Update-Next", strconv.FormatInt(next, 10))
	h.Set("X-Space-Mounted", "1")
	installations.observe("sam", h, now)
	get := func(at time.Time) clientVersion {
		t.Helper()
		reports := installations.versions(at)["sam"]
		if len(reports) != 1 {
			t.Fatal("unexpected installation count", len(reports))
		}
		return reports[0]
	}
	c := get(now)
	if c.UpdateState != "wave" || c.Channel != "official" || c.Available != "1.1.0" || c.NextCheck != next || c.MountedAt == 0 {
		t.Fatal(c)
	}
	if old := get(now.Add(11 * time.Minute)); old.NextCheck != 0 || old.UpdateState != "" || old.Channel != "official" {
		t.Fatal("stale update status", old)
	}
	h.Del("X-Space-Mounted")
	h.Set("X-Space-Update-Channel", "custom")
	h.Set("X-Space-Update-State", "failed")
	h.Set("X-Space-Update-Version", "private.example.org")
	h.Set("X-Space-Update-Next", strconv.FormatInt(now.Add(48*time.Hour).UnixMilli(), 10))
	installations.observe("sam", h, now.Add(time.Second))
	if c = get(now); c.Channel != "custom" || c.Available != "" || c.NextCheck != 0 || c.MountedAt == 0 {
		t.Fatal(c)
	}
	h.Set("X-Space-Update-Version", "1.1.0")
	h.Add("X-Space-Update-Channel", "official")
	installations.observe("sam", h, now.Add(2*time.Second))
	if c = get(now); c.Channel != "" || c.Available != "" {
		t.Fatal("ambiguous channel", c)
	}
	h.Set("X-Space-Update-Channel", "manual")
	h.Set("X-Space-Update-State", "manual")
	installations.observe("sam", h, now.Add(3*time.Second))
	if c = get(now); c.Channel != "manual" || c.Available != "" {
		t.Fatal("manual channel", c)
	}
}

func TestDeviceReportsRequireVerifiedCredential(t *testing.T) {
	updateFixture(t)
	now := time.Now()
	id := strings.Repeat("a", 64)
	user := "sam"
	h := clientHeaders("1.0.0", 2)
	h.Set("X-Space-Credential", id)
	installations.observe(user, h, now)
	data := map[string]any{"items": []map[string]any{{"id": id, "username": user, "created": now.UnixMilli()}}}
	members := map[string]memberGrants{user: {"common": "write"}}
	attachDeviceReports(data, members)
	reports := data["reports"].([]deviceReport)
	if len(reports) != 1 || reports[0].ID != "" {
		t.Fatal("unverified client linked to a revocable credential")
	}
	ref := deviceReference(user, id)
	installations.record(user, h, now.Add(time.Second), ref)
	attachDeviceReports(data, members)
	reports = data["reports"].([]deviceReport)
	if len(reports) != 1 || reports[0].ID != id {
		t.Fatal("credential was not linked")
	}
	encoded, _ := json.Marshal(reports)
	if strings.Contains(string(encoded), ref) || strings.Contains(string(encoded), h.Get("X-Space-Device")) {
		t.Fatal("leaked internal identifier")
	}
	attachDeviceReports(data, nil)
	if len(data["reports"].([]deviceReport)) != 0 {
		t.Fatal("exposed a removed user's report")
	}
}
