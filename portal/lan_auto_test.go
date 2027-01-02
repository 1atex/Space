package main

import (
	"bytes"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestAutoSwarm(t *testing.T) {
	f := setupQuick(t)
	prev := lan
	defer func() { lan = prev }()
	file := filepath.Join(t.TempDir(), "autoswarm.json")
	restart := func() { lan = newLAN(); lan.auto.path = file }
	restart()
	for _, u := range []string{"owner", "writer", "reader"} {
		a := policies[u]
		a.Folders[0].ID = "shared"
		a.Folders = append(a.Folders, folderInfo{ID: "private", Name: "Private", Kind: "personal", WorkspaceID: "team"})
		policies[u] = a
	}
	network := "192.0.2.1"
	type payload = map[string]any
	post := func(user, op string, data payload, want int) payload {
		t.Helper()
		body, _ := json.Marshal(data)
		method := "POST"
		if data == nil {
			method = "GET"
		}
		req := httptest.NewRequest(method, "https://"+domain+"/_space/api/"+op, bytes.NewReader(body))
		req.Header.Set("X-Space", "1")
		req.Header.Set("X-Real-IP", network)
		req.Header.Set("Content-Type", "application/json")
		if user != "" {
			if op == "autoswarm" {
				key := token()
				sessions[key] = credentials{u: user, p: "test", until: time.Now().Add(time.Hour)}
				defer delete(sessions, key)
				req.AddCookie(&http.Cookie{Name: cookieName, Value: key})
			} else {
				req.SetBasicAuth(user, "test")
			}
		}
		rec := httptest.NewRecorder()
		f.ServeHTTP(rec, req)
		if rec.Code != want {
			t.Fatalf("%s %s got %d expected %d", user, op, rec.Code, want)
		}
		var result payload
		if want == 200 && json.Unmarshal(rec.Body.Bytes(), &result) != nil {
			t.Fatal("invalid reply")
		}
		return result
	}
	source := payload{"device": token(), "address": "10.0.0.5:12500", "fingerprint": token(), "folders": []string{"Общая", "Private"}}
	receiver := payload{"device": token()}
	toggle := payload{"folderId": "shared", "enabled": true}
	post("", "autoswarm", nil, 401)
	post("reader", "autoswarm", toggle, 403)
	post("owner", "autoswarm", payload{"folderId": "private", "enabled": true}, 400)
	post("owner", "autoswarm", payload{"folderId": "shared", "enabled": "on"}, 400)
	post("", "lan-auto", receiver, 401)
	post("writer", "lan-auto", payload{"device": token(), "address": "8.8.8.8:8080", "fingerprint": token(), "folders": []string{"Общая"}}, 400)
	if len(post("reader", "lan-folders", payload{}, 200)["folders"].([]any)) != 0 {
		t.Fatal("enabled by default")
	}
	post("owner", "autoswarm", toggle, 200)
	if list := post("reader", "lan-folders", payload{}, 200)["folders"].([]any); len(list) != 1 || list[0] != "Общая" {
		t.Fatal("wrong visible folders")
	}
	discover := func(want int) payload {
		t.Helper()
		list := post("reader", "lan-auto", receiver, 200)["peers"].([]any)
		if len(list) != want {
			t.Fatalf("expected %d sources, got %d", want, len(list))
		}
		if want == 0 {
			return nil
		}
		return list[0].(payload)
	}
	post("writer", "lan-auto", source, 200)
	if len(post("outsider", "lan-auto", payload{"device": token()}, 200)["peers"].([]any)) != 0 {
		t.Fatal("outsider discovered a peer")
	}
	network = "192.0.2.2"
	discover(0)
	network = "192.0.2.1"
	first := discover(1)
	if first["address"] != source["address"] || first["fingerprint"] != source["fingerprint"] || len(first["folders"].([]any)) != 1 {
		t.Fatal("wrong source")
	}
	pair := first["pair"]
	post("writer", "lan-auto", source, 200)
	if discover(1)["pair"] != pair {
		t.Fatal("heartbeat changed pair")
	}
	post("reader", "lan-ticket", payload{"pair": pair, "path": "/Private/a"}, 403)
	issue := func(pair any) payload {
		t.Helper()
		req := payload{"path": quickPath, "pair": pair}
		grant := post("reader", "lan-ticket", req, 200)
		return payload{"ticket": grant["ticket"], "fingerprint": source["fingerprint"]}
	}
	old := issue(pair)
	post("writer", "lan-redeem", old, 200)
	post("writer", "lan-redeem", old, 403)
	post("reader", "lan-blocks", payload{"path": quickPath, "pair": pair, "etag": fmt.Sprintf("\"%x\"", "old"), "block": "3", "offset": "0", "count": "1"}, 200)
	old = issue(pair)
	source["address"] = "10.0.0.6:24482"
	post("writer", "lan-auto", source, 200)
	post("writer", "lan-redeem", old, 403)
	if discover(1)["pair"] == pair {
		t.Fatal("stale address")
	}
	restart()
	discover(0)
	post("writer", "lan-auto", source, 200)
	pair = discover(1)["pair"]
	old = issue(pair)
	info := policies["reader"]
	policies["reader"] = accountInfo{expiry: info.expiry}
	post("writer", "lan-redeem", old, 403)
	policies["reader"] = info
	old = issue(pair)
	post("owner", "autoswarm", payload{"username": "writer", "enabled": false}, 200)
	post("writer", "lan-redeem", old, 403)
	discover(0)
	restart()
	source["device"] = token()
	if post("writer", "lan-auto", source, 200)["blocked"] != true {
		t.Fatal("rotated device evaded exclusion")
	}
	post("owner", "autoswarm", payload{"username": "writer", "enabled": true}, 200)
	post("writer", "lan-auto", source, 200)
	old = issue(discover(1)["pair"])
	toggle["enabled"] = false
	post("owner", "autoswarm", toggle, 200)
	post("writer", "lan-redeem", old, 403)
	discover(0)
	toggle["enabled"] = true
	post("owner", "autoswarm", toggle, 200)
	post("writer", "lan-auto", source, 200)
	old = issue(discover(1)["pair"])
	post("writer", "lan-auto", payload{"device": source["device"], "disabled": true}, 200)
	post("writer", "lan-redeem", old, 403)
	discover(0)
	for i := 0; i < 10; i++ {
		source["address"] = fmt.Sprintf("10.0.1.%d:8090", i+1)
		source["fingerprint"] = token()
		source["device"] = token()
		post("writer", "lan-auto", source, 200)
	}
	chosen := discover(8)
	source["fingerprint"] = chosen["fingerprint"]
	old = issue(chosen["pair"])
	lan.expire(time.Now().Add(autoLease))
	post("writer", "lan-redeem", old, 403)
	discover(0)
	data, e := os.ReadFile(file)
	if e != nil || strings.Contains(string(data), "10.0.") || strings.Contains(string(data), field(source, "device")) {
		t.Fatal("persisted address or secret")
	}
}
