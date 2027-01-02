package main

import (
	"bytes"
	"encoding/json"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"strconv"
)

// Rollout controls timing only. Each client still verifies the publisher signature.
type rolloutRule struct {
	Version        string `json:"version"`
	Percent        *int   `json:"percent"`
	Paused         bool   `json:"paused"`
	StopOnRollback bool   `json:"stopOnRollback"`
}

func rolloutPath() string { return filepath.Join(filepath.Dir(installerPath()), "rollout.json") }
func pausePath(m updateManifest) string {
	return filepath.Join(filepath.Dir(installations.path), "rollout-"+m.SHA256+".paused")
}
func rolloutFor(m updateManifest) (rolloutRule, bool) {
	var p rolloutRule
	f, err := os.Open(rolloutPath())
	if os.IsNotExist(err) {
		return p, false
	}
	hold := rolloutRule{Paused: true}
	if err != nil {
		return hold, true
	}
	defer f.Close()
	raw, err := io.ReadAll(io.LimitReader(f, 4097))
	if err != nil || len(raw) > 4096 {
		return hold, true
	}
	d := json.NewDecoder(bytes.NewReader(raw))
	d.DisallowUnknownFields()
	if d.Decode(&p) != nil || d.Decode(new(any)) != io.EOF || p.Version != m.Version || p.Percent == nil || *p.Percent < 0 || *p.Percent > 100 {
		return hold, true
	}
	return p, true
}
func (p rolloutRule) allow(group string, m updateManifest) bool {
	if p.Paused || p.Percent == nil {
		return false
	}
	if p.StopOnRollback {
		if _, err := os.Stat(pausePath(m)); !os.IsNotExist(err) {
			return false
		}
	}
	if *p.Percent == 100 || group == "pilot" {
		return true
	}
	value, err := strconv.Atoi(group)
	return err == nil && strconv.Itoa(value) == group && value >= 0 && value < *p.Percent
}

// Only the authenticated installation reporting route on a publisher can trip
// this optional brake. Public update requests never write rollout state.
func recordRollback(h http.Header) {
	rejected := h.Get("X-Space-Update-Rejected")
	if rejected == "" || !versionPattern.MatchString(rejected) || h.Get("X-Space-Update-Version") != rejected ||
		h.Get("X-Space-Mounted") != "1" || !devicePattern.MatchString(h.Get("X-Space-Device")) {
		return
	}
	snapshot := currentRelease()
	if snapshot == nil || snapshot.manifest.Version != rejected {
		return
	}
	rule, ok := rolloutFor(snapshot.manifest)
	if !ok || !rule.StopOnRollback {
		return
	}
	f, err := os.OpenFile(pausePath(snapshot.manifest), os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
	if err == nil {
		f.Close()
	}
}

func rolloutResponse(w http.ResponseWriter, r *http.Request, m updateManifest) bool {
	w.Header().Set("Cache-Control", "private, no-store")
	w.Header().Add("Vary", "X-Space-Update-Group")
	p, configured := rolloutFor(m)
	if !configured {
		return true
	}
	group := r.Header.Get("X-Space-Update-Group")
	if len(r.Header.Values("X-Space-Update-Group")) != 1 {
		group = ""
	}
	if p.allow(group, m) {
		return true
	}
	if group != "" {
		w.Header().Set("X-Space-Rollout", "wait")
		return true
	}
	// Pre-0.21 clients do not understand a hold. Never send them the new offer.
	w.Header().Set("Retry-After", "300")
	w.WriteHeader(http.StatusServiceUnavailable)
	return false
}
