package main

import (
	"crypto/sha256"
	"fmt"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
)

func TestWorkflow(t *testing.T) {
	base := t.TempDir()
	docker := filepath.Join(base, "docker")
	mock := "#!/bin/sh\nset -eu\n[ \"$2\" != \"--project-name\" ] || [ -z \"$" + "{SPACE_DATA:-}\" ] || exit 23\necho \"$*\" >> \"$CALLS\"\ncase \"$*\" in\n" +
		"  context*) echo unix:///var/run/docker.sock;;\n" +
		"  'compose version --short') echo 2.40.3+ds1;;\n" +
		"  *'admin prepare'|*'admin reset-code') read -r code; [ \"$" + "{#code}\" = 32 ]; echo setup=created;;\n" +
		"  *'admin -B - inspect '*) if [ -f \"$CALLS.busy\" ]; then count=1; else count=0; fi; if [ -f \"$CALLS.full\" ]; then free=100; else free=300000000; fi; printf '{\"required\":268435456,\"free\":%s,\"active\":%s}' \"$free\" \"$count\";;\n" +
		"  *'admin backup before-update-'*) if [ -f \"$CALLS.backup-failure\" ]; then exit 13; fi;;\n" +
		"  *'admin backup fail.tar') exit 42;;\n" +
		"  *'ps --status running -q sftpgo') if [ -f \"$CALLS.on\" ];then echo service;fi;;\n" +
		"  *'up -d --wait sftpgo'*) touch \"$CALLS.on\";;\n" +
		"esac\n"
	if err := os.WriteFile(docker, []byte(mock), 0700); err != nil {
		t.Fatal(err)
	}
	calls := filepath.Join(base, "calls")
	t.Setenv("CALLS", calls)
	t.Setenv("PATH", base+":"+os.Getenv("PATH"))
	t.Setenv("SPACE_DATA", "invalid")
	t.Setenv("DOCKER_CONTEXT", "")
	t.Setenv("DOCKER_HOST", "")
	dir := filepath.Join(base, "veldisk")
	bundle := filepath.Join(base, "server.tar.gz")
	content := fixture(t, "", 0)
	hash := fmt.Sprintf("%x", sha256.Sum256(content))
	if err := os.WriteFile(bundle, content, 0600); err != nil {
		t.Fatal(err)
	}
	listener, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	port := fmt.Sprint(listener.Addr().(*net.TCPAddr).Port)
	listener.Close()
	invoke := func(cmd string, args ...string) error {
		if cmd == "rollback" || cmd == "update" {
			args = append(args, "--local-probe", "--wait", "0s")
		}
		return run(cmd, append([]string{"--dir", dir}, args...))
	}
	must := func(cmd string, args ...string) {
		t.Helper()
		if err := invoke(cmd, args...); err != nil {
			t.Fatal(err)
		}
	}
	must("install", "--domain", "drive.localhost", "--proxy", "external", "--http-port", port, "--bundle", bundle, "--sha256", hash)
	s, err := load(dir)
	if err != nil {
		t.Fatal(err)
	}
	must("install", "--non-interactive")
	if invoke("install", "--domain", "wrong.test") == nil {
		t.Fatal("changed domain")
	}
	if invoke("update", "--bundle", bundle, "--sha256", "bad") == nil {
		t.Fatal("accepted bad digest")
	}
	web, err := net.Listen("tcp4", "127.0.0.1:"+port)
	if err != nil {
		t.Fatal(err)
	}
	var requests atomic.Int32
	var failAt atomic.Int32
	fake := &http.Server{Handler: http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Host != "drive.localhost" {
			w.WriteHeader(400)
			return
		}
		if count, threshold := requests.Add(1), failAt.Load(); threshold > 0 && count >= threshold && count < threshold+3 {
			w.WriteHeader(503)
			return
		}
		if r.Method == "PROPFIND" && r.URL.Path == "/" {
			w.WriteHeader(401)
			return
		}
		if r.URL.Path == "/space/Space.exe" || r.URL.Path == "/space/landing.html" {
			w.WriteHeader(200)
			return
		}
		w.WriteHeader(404)
	})}
	go fake.Serve(web)
	defer fake.Close()
	must("update", "--bundle", bundle, "--sha256", hash, "--plan")
	if log, err := os.ReadFile(calls); err != nil || strings.Contains(string(log), " stop ") || strings.Contains(string(log), " pull ") {
		t.Fatalf("plan changed the stack")
	}
	for _, reason := range []string{"busy", "full", "backup-failure"} {
		flag := calls + "." + reason
		if err := os.WriteFile(flag, []byte("1"), 0600); err != nil {
			t.Fatal(err)
		}
		if invoke("update", "--bundle", bundle, "--sha256", hash) == nil {
			t.Fatalf("ignored %s", reason)
		}
		if err := os.Remove(flag); err != nil {
			t.Fatal(err)
		}
		if before, err := load(dir); err != nil || before != s {
			t.Fatalf("state changed despite %s", reason)
		}
	}
	// The current endpoint still works, then the candidate fails all three probes.
	failAt.Store(requests.Load() + 4)
	if err := invoke("update", "--bundle", bundle, "--sha256", hash); err == nil || !strings.Contains(err.Error(), "candidate failed external checks") {
		t.Fatalf("ignored failed post-activation check: %v", err)
	}
	if before, err := load(dir); err != nil || before != s {
		t.Fatalf("bad release persisted after failed endpoint")
	}
	if log, err := os.ReadFile(calls); err != nil || !strings.Contains(string(log), "up -d --wait sftpgo portal caddy") {
		t.Fatal("old stack was not restarted")
	}
	failAt.Store(0)
	must("update", "--bundle", bundle, "--sha256", hash)
	next, err := load(dir)
	if err != nil || next.Previous != s.Current || next.Volume != s.Volume || next.Current == s.Current {
		t.Fatal("bad update state", err)
	}
	if invoke("backup", "--archive", "fail.tar") == nil {
		t.Fatal("masked backup error")
	}
	log, err := os.ReadFile(calls)
	if err != nil || strings.Count(string(log), "--no-deps init") != 1 || !strings.HasSuffix(string(log), "up -d --wait sftpgo portal caddy\n") {
		t.Fatalf("incorrect workflow: %s", log)
	}
	must("rollback")
	back, err := load(dir)
	if err != nil || back.Current != s.Current || back.Volume != s.Volume {
		t.Fatal("bad rollback state", err)
	}
	if err = os.WriteFile(filepath.Join(next.path(), "downloads", "Space.exe"), []byte("new"), 0644); err != nil {
		t.Fatal(err)
	}
	if invoke("rollback") == nil {
		t.Fatal("accepted changed executable")
	}
	if err = os.Remove(s.marker()); err != nil {
		t.Fatal(err)
	}
	if invoke("install") == nil {
		t.Fatal("missing data volume accepted")
	}
}

// This opt-in integration check only renders Compose models. It starts no containers.
func TestReleaseConfig(t *testing.T) {
	bundle := os.Getenv("VELDISK_TEST_BUNDLE")
	if bundle == "" {
		t.Skip("set VELDISK_TEST_BUNDLE to a trusted local server bundle")
	}
	for _, proxy := range []string{"caddy", "external"} {
		o := options{dir: t.TempDir(), domain: "drive.example.org", proxy: proxy, bundle: bundle}
		s, err := newState(o)
		if err != nil {
			t.Fatal(err)
		}
		if err := s.dockerCheck(); err != nil {
			t.Fatal(err)
		}
		s.Current, err = stage(o)
		if err != nil {
			t.Fatal(err)
		}
		if err = s.config(); err != nil {
			t.Fatal(err)
		}
		if err = s.verifyRelease(); err != nil {
			t.Fatal(err)
		}
	}
}
