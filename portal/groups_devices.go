package main

import (
	"crypto/sha256"
	"encoding/hex"
	"time"
)

// Only a credential verified by resolve can associate a report with a
// revocable grant. Client-supplied installation IDs are for display only.
type deviceContextKey struct{}

func deviceReference(user, id string) string {
	digest := sha256.Sum256([]byte(user + "\x00" + id))
	return hex.EncodeToString(digest[:])
}

func (s *clientRegistry) forget(user, id string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.open(time.Now()) == nil {
		_, _ = s.db.Exec("DELETE FROM clients WHERE username=? AND credential=?", user, deviceReference(user, id))
	}
}

type deviceReport struct {
	clientVersion
	Username string `json:"username"`
	ID       string `json:"id,omitempty"`
	Created  int64  `json:"created,omitempty"`
}

func attachDeviceReports(data map[string]any, members map[string]memberGrants) {
	devices, _ := data["items"].([]map[string]any)
	grants := make(map[string]map[string]any, len(devices))
	for _, item := range devices {
		grants[deviceReference(field(item, "username"), field(item, "id"))] = item
	}
	reports := []deviceReport{}
	for name, versions := range installations.versions(time.Now()) {
		if members[name] == nil {
			continue
		}
		for _, client := range versions {
			entry := deviceReport{Username: name, clientVersion: client}
			if client.credential != "" {
				item, ok := grants[client.credential]
				if !ok {
					continue
				}
				entry.ID = field(item, "id")
				entry.Created, _ = item["created"].(int64)
				delete(grants, client.credential)
			}
			reports = append(reports, entry)
		}
	}
	data["reports"] = reports
}

const groupDeviceSchema = `
CREATE TABLE IF NOT EXISTS device_activity(id TEXT PRIMARY KEY, seen INTEGER NOT NULL, version TEXT NOT NULL);
CREATE TRIGGER IF NOT EXISTS drop_device_activity AFTER DELETE ON devices BEGIN DELETE FROM device_activity WHERE id=OLD.id; END;
`

// Called with the device lock after verifying a browser-issued credential.
// A missing status report must never block access to the drive.
func (s *deviceStore) touchDevice(id, version string) {
	if !versionPattern.MatchString(version) {
		return
	}
	now := time.Now()
	if v, ok := s.activity[id]; ok && v.Version == version && now.UnixMilli()-v.LastSeen < heartbeat.Milliseconds() {
		return
	}
	if s.activity == nil {
		s.activity = map[string]clientVersion{}
	}
	if len(s.activity) < maxInstallations {
		s.activity[id] = clientVersion{Version: version, LastSeen: now.UnixMilli()}
	}
	_, _ = s.db.Exec("INSERT INTO device_activity(id,seen,version) VALUES(?,?,?) ON CONFLICT(id) DO UPDATE SET seen=excluded.seen,version=excluded.version WHERE device_activity.seen<? OR device_activity.version<>excluded.version", id, now.UnixMilli(), version, now.Add(-heartbeat).UnixMilli())
}

// Only reached with authenticated owner credentials and a current owner ACL.
func (s *deviceStore) administer(op string, d map[string]any) (map[string]any, error) {
	s.Lock()
	defer s.Unlock()
	if e := s.open(); e != nil {
		return nil, e
	}
	if op == "group-revoke" {
		id, name := field(d, "id"), field(d, "username")
		if !lanHex.MatchString(id) || !memberName.MatchString(name) {
			return nil, memberBadName
		}
		result, e := s.db.Exec("DELETE FROM devices WHERE id=? AND login=?", id, name)
		if e != nil {
			return nil, e
		}
		if n, e := result.RowsAffected(); e != nil || n != 1 {
			return nil, memberError("Устройство уже отключено или не найдено.")
		}
		installations.forget(name, id)
		if s.requests[id].login == name {
			delete(s.requests, id)
		}
		return map[string]any{"ok": true}, nil
	}
	if op != "group-devices" {
		return nil, memberDenied
	}
	rows, e := s.db.Query("SELECT d.id,d.login,d.created,coalesce(a.seen,0),coalesce(a.version,'') FROM devices d LEFT JOIN device_activity a ON d.id=a.id ORDER BY coalesce(a.seen,d.created) DESC,d.login,d.id")
	if e != nil {
		return nil, e
	}
	defer rows.Close()
	items := []map[string]any{}
	for rows.Next() {
		var username, id, version string
		var created, seen int64
		if e = rows.Scan(&id, &username, &created, &seen, &version); e != nil {
			return nil, e
		}
		items = append(items, map[string]any{"id": id, "username": username, "created": created, "lastSeen": seen, "version": version})
	}
	return map[string]any{"items": items}, rows.Err()
}
