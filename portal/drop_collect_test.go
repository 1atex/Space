package main

import (
	"encoding/json"
	"strings"
	"testing"
	"time"
)

func TestDropCollection(t *testing.T) {
	s, legacy := dropSetup(t)
	link, err := s.manage("drop-create", "POST", map[string]any{"workspaceId": "project", "days": 1, "gib": 1, "grouped": true})
	if err != nil {
		t.Fatal(err)
	}
	id := link.(map[string]any)["id"].(string)
	if _, err := s.manage("drop-report", "POST", map[string]any{"id": legacy}); err == nil {
		t.Fatal("legacy link unexpectedly has a report")
	}
	inspect := func() string {
		code, v := dropPost(id, "inspect", "", "", 0)
		batch, _ := v["batch"].(string)
		if code != 200 || len(v) != 4 || !dropID.MatchString(batch) {
			t.Fatalf("unexpected guest response %d", code)
		}
		return batch
	}
	start := func(batch, sender string, size int64, want int) string {
		t.Helper()
		body, _ := json.Marshal(map[string]any{"name": "video.mov", "size": size, "batch": batch, "sender": sender})
		code, v := dropPost(id, "start", "", string(body), 0)
		if code != want {
			t.Fatalf("sender %q got %d, want %d", sender, code, want)
		}
		job, _ := v["upload"].(string)
		return job
	}
	first, second := inspect(), inspect()
	if first == second {
		t.Fatal("two forms shared an upload batch")
	}
	for _, invalid := range []string{"", "..", "a/b", "a\\b", "CON", ".space-x", "guest · title", "name."} {
		start(first, invalid, 1, 400)
	}
	start("", "Анна", 1, 400)
	for i, batch := range []string{first, first, second} {
		job := start(batch, "Анна", 3, 200)
		if _, err := s.db.Exec("UPDATE jobs SET state='done',updated=? WHERE id=?", i+1, job); err != nil {
			t.Fatal(err)
		}
	}
	start(second, "Анна", 1, 200)
	start(inspect(), "Guest", (1<<30)-9, 507)
	if code, _ := dropPost(id, "report", "", "", 0); code == 200 {
		t.Fatal("public endpoint returned the report")
	}
	target := map[string]any{"id": id}
	response, err := s.manage("drop-report", "POST", target)
	if err != nil {
		t.Fatal(err)
	}
	items := response.(map[string]any)["items"].([]dropReceipt)
	if len(items) != 2 || items[0].Folder == items[1].Folder || !strings.HasPrefix(items[0].Folder, "Анна · ") ||
		items[0].Files != 1 || items[0].Bytes != 3 || items[1].Files != 2 || items[1].Bytes != 6 || items[1].At != 2 {
		t.Fatalf("expected two distinct folders with completed uploads only, got %+v", items)
	}
	if _, err := s.manage("drop-revoke", "POST", target); err != nil {
		t.Fatal(err)
	}
	if _, err := s.manage("drop-report", "POST", target); err == nil {
		t.Fatal("report available after revocation")
	}
	s.cleanup(time.Now())
	var count int
	if err := s.db.QueryRow("SELECT (SELECT COUNT(*) FROM senders) + (SELECT COUNT(*) FROM collections)").Scan(&count); err != nil || count != 0 {
		t.Fatal("stale sender metadata", count, err)
	}
}
