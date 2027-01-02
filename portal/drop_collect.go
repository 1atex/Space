package main

import (
	"crypto/sha256"
	"encoding/hex"
	"strings"
)

// Scope the suffix to this form session. Equal display names from two
// different guests must not place their files in the same directory.
func dropSender(link, batch, name string) string {
	if !dropID.MatchString(batch) || !workspaceLabelValid(name) || strings.HasPrefix(name, ".") {
		return ""
	}
	digest := sha256.Sum256([]byte(link + "\x00" + batch))
	return name + " · " + hex.EncodeToString(digest[:10])
}

type dropReceipt struct {
	Folder string `json:"folder"`
	Files  int64  `json:"files"`
	Bytes  int64  `json:"bytes"`
	At     int64  `json:"at"`
}

func (s *dropStore) report(id string) (any, error) {
	link, _, err := s.lookup(id)
	if err != nil {
		return nil, err
	}
	if !link.grouped {
		return nil, bad
	}
	rows, err := s.db.Query(`SELECT s.label, COUNT(*), SUM(j.size), MAX(j.updated)
        FROM jobs j JOIN senders s ON s.job=j.id
        WHERE j.link=? AND j.state='done' GROUP BY s.label ORDER BY MAX(j.updated) DESC,s.label`, id)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	items := []dropReceipt{}
	for rows.Next() {
		var r dropReceipt
		if err := rows.Scan(&r.Folder, &r.Files, &r.Bytes, &r.At); err != nil {
			return nil, err
		}
		items = append(items, r)
	}
	return map[string]any{"items": items}, rows.Err()
}
