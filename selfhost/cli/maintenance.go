package main

import (
	_ "embed"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"time"
)

// Run inside the currently installed admin image. This works before upgrading a 0.20 volume.
//
//go:embed inspect_volume.py
var inspectScript string

type report struct {
	Required int64
	Free     int64
	Active   int
}

func (s state) inspect(action string) (report, error) {
	var r report
	cmd := s.command("run", "--rm", "-T", "--no-deps", "--entrypoint", "python3", "admin", "-B", "-", action, s.Volume)
	cmd.Stdin = strings.NewReader(inspectScript)
	out, err := cmd.Output()
	if err != nil {
		return r, fmt.Errorf("volume %s: %w", action, err)
	}
	if action == "probe" {
		return r, nil
	}
	if json.Unmarshal(out, &r) != nil || r.Required < 256<<20 || r.Free < 0 || r.Active < 0 {
		return r, errors.New("invalid maintenance report")
	}
	fmt.Printf("Free %.2f GiB, backup including reserve %.2f GiB, active transfer signals %d\n", float64(r.Free)/(1<<30), float64(r.Required)/(1<<30), r.Active)
	if r.Free < r.Required {
		return r, errors.New("insufficient backup space, services unchanged")
	}
	return r, nil
}

func (s state) waitIdle(o options) error {
	deadline := time.Now().Add(o.wait)
	for {
		r, err := s.inspect("inspect")
		if err != nil || r.Active == 0 {
			return err
		}
		if o.plan {
			return errors.New("active transfers, try again during a maintenance window")
		}
		left := time.Until(deadline)
		if left <= 0 {
			return errors.New("active transfers, services unchanged")
		}
		time.Sleep(min(left, 5*time.Second))
	}
}

func (s state) checkPublic(local bool) error {
	for _, v := range []struct {
		method, path string
		status       int
	}{
		{"GET", "/space/landing.html", 200}, {"HEAD", "/space/Space.exe", 200}, {"PROPFIND", "/", 401},
	} {
		if err := s.requestProbe(v.method, v.path, v.status, local); err != nil {
			return err
		}
	}
	return nil
}

func (s state) validateCandidate(local bool) error {
	if _, err := s.inspect("probe"); err != nil {
		return err
	}
	var err error
	for attempt := 0; attempt < 3; attempt++ {
		if attempt > 0 {
			time.Sleep(2 * time.Second)
		}
		if err = s.checkPublic(local); err == nil {
			return nil
		}
	}
	return fmt.Errorf("candidate failed external checks: %w", err)
}

func (s state) change(cmd string, o options) error {
	if o.localProbe && s.Proxy == "caddy" {
		return errors.New("--local-probe requires an external TLS proxy")
	}
	if o.localProbe {
		fmt.Println("Loopback HTTP checks selected. Public DNS and TLS will not be checked.")
	}
	next := s
	keepCandidate := false
	if cmd == "rollback" {
		if s.Previous.ID == "" {
			return errors.New("no previous release recorded")
		}
		next.Current = s.Previous
		if err := next.check(o); err != nil {
			return err
		}
	} else {
		cmp, err := compareVersions(version, s.version())
		if err != nil {
			return err
		}
		if cmp < 0 {
			return errors.New("downgrade refused, use rollback for a recorded compatible release")
		}
		if o.bundle == "" || o.sha == "" {
			return errors.New("update requires --sha256 for a local bundle")
		}
		rel, err := stage(o)
		if err != nil {
			return err
		}
		next.Current = rel
		defer func() {
			if !keepCandidate {
				os.RemoveAll(next.path())
			}
		}()
		if err := next.config(); err != nil {
			return err
		}
	}
	if next.Current.Layout != s.Current.Layout {
		return errors.New("incompatible data layout, migrate manually")
	}
	next.Previous = s.Current
	fmt.Printf("Veldisk %s -> %s, compatible layout %d.\n", s.version(), next.version(), layout)
	fmt.Printf("Data %s. Services stop during the archive, verification and restart. Wait for transfers up to %s.\n", s.Data, o.wait)
	if err := checkSpace(s.dir); err != nil {
		return err
	}
	if err := s.checkPublic(o.localProbe); err != nil {
		if cmd != "rollback" {
			return fmt.Errorf("current endpoint check failed before maintenance: %w", err)
		}
		fmt.Fprintf(os.Stderr, "Current endpoint unavailable: %v. Checking the previous release after rollback.\n", err)
	}
	if !o.plan {
		if err := next.compose("--profile", "maintenance", "pull", "--policy", "missing"); err != nil {
			return err
		}
	}
	if err := s.waitIdle(o); err != nil {
		return err
	}
	if o.plan {
		fmt.Println("Plan passed. No changes applied. Run again without --plan at the start of your maintenance window.")
		return nil
	}
	if err := s.check(o); err != nil {
		return err
	}
	name := time.Now().UTC().Format("before-" + cmd + "-20060102-150405.000000000.tar")
	fmt.Printf("Stopping services for verified backup %s\n", filepath.Join(s.Data, "backups", name))
	activate := func() error {
		if err := s.compose("stop", "-t", "300", "caddy"); err != nil {
			return err
		}
		if err := s.compose("stop", "portal", "sftpgo"); err != nil {
			return err
		}
		if err := s.compose("run", "--rm", "-T", "--no-deps", "admin", "backup", name); err != nil {
			return err
		}
		keepCandidate = true
		if err := next.startServices(); err != nil {
			return err
		}
		if err := next.validateCandidate(o.localProbe); err != nil {
			return err
		}
		if cmd == "update" {
			if err := next.persistCLI(); err != nil {
				return err
			}
		}
		return next.save()
	}
	if err := activate(); err != nil {
		fmt.Fprintln(os.Stderr, "Could not activate candidate. Restarting previous compatible services without overwriting user data.")
		if e := s.check(o); e != nil {
			return errors.Join(err, e)
		}
		if e := s.compose("up", "-d", "--wait", "sftpgo", "portal", "caddy"); e != nil {
			return errors.Join(err, fmt.Errorf("previous release restart failed: %w", e))
		}
		if e := s.validateCandidate(o.localProbe); e != nil {
			return errors.Join(err, fmt.Errorf("previous endpoint check failed: %w", e))
		}
		fmt.Fprintf(os.Stderr, "Previous release %s is healthy.\n", s.version())
		return err
	}
	fmt.Printf("Veldisk %s active. Keep the private backup off-host.\n", next.version())
	return nil
}
