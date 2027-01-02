package main

import (
	"errors"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
)

func (s state) dockerCheck() error {
	if err := exec.Command("docker", "info", "--format", "{{.ServerVersion}}").Run(); err != nil {
		return fmt.Errorf("local Docker Engine unavailable. Check docker info as the current user: %w", err)
	}
	endpoint, err := exec.Command("docker", "context", "inspect", "--format", "{{.Endpoints.docker.Host}}").Output()
	if err != nil {
		return fmt.Errorf("cannot check local Docker context: %w", err)
	}
	host := strings.TrimSpace(string(endpoint))
	if h := os.Getenv("DOCKER_HOST"); h != "" && os.Getenv("DOCKER_CONTEXT") == "" {
		host = h
	}
	if !strings.HasPrefix(host, "unix://") {
		return errors.New("use a local Docker socket. Volume paths must exist on this host")
	}
	output, err := exec.Command("docker", "compose", "version", "--short").Output()
	if err != nil {
		return errors.New("install the Docker Compose plugin")
	}
	var a, b, c int
	_, err = fmt.Sscanf(strings.TrimPrefix(strings.TrimSpace(string(output)), "v"), "%d.%d.%d", &a, &b, &c)
	if err != nil || a < 2 || a == 2 && (b < 24 || b == 24 && c < 4) {
		return errors.New("Docker Compose 2.24.4 or newer is required")
	}
	return nil
}

func (s state) config() error {
	if err := atomicWrite(filepath.Join(s.path(), ".env"), strings.NewReader(s.env()), 0600); err != nil {
		return err
	}
	return s.compose("--profile", "maintenance", "config", "--quiet")
}

func (s state) command(args ...string) *exec.Cmd {
	a := []string{"compose", "--project-name", "veldisk-" + s.Volume[:12], "--env-file", ".env", "-f", "compose.yaml"}
	if s.Proxy != "caddy" {
		a = append(a, "-f", "external.yaml")
	}
	cmd := exec.Command("docker", append(a, args...)...)
	cmd.Dir = s.path()
	for _, v := range os.Environ() {
		if !strings.HasPrefix(v, "SPACE_") && !strings.HasPrefix(v, "COMPOSE_") && !strings.HasPrefix(v, "PWD=") {
			cmd.Env = append(cmd.Env, v)
		}
	}
	cmd.Stderr = os.Stderr
	return cmd
}

func (s state) compose(args ...string) error {
	cmd := s.command(args...)
	cmd.Stdout = os.Stdout
	if err := cmd.Run(); err != nil {
		return fmt.Errorf("compose %s: %w", strings.Join(args, " "), err)
	}
	return nil
}

func (s state) code(action string) error {
	secret, err := token()
	if err != nil {
		return err
	}
	cmd := s.command("run", "--rm", "-T", "--no-deps", "admin", action)
	cmd.Stdin = strings.NewReader(secret + "\n")
	out, err := cmd.Output()
	if err != nil {
		return fmt.Errorf("admin %s failed: %w", action, err)
	}
	switch strings.TrimSpace(string(out)) {
	case "setup=created":
		fmt.Printf("\nOwner setup at https://%s/space/setup.html\nPrivate setup code (30 minutes)  %s\nKeep this code private.\n\n", s.Domain, secret)
	case "setup=pending":
		fmt.Printf("Complete setup at https://%s/space/setup.html with your original code. To replace it, run %s setup-code\n", s.Domain, filepath.Join(s.dir, "veldisk"))
	case "setup=complete":
	default:
		return errors.New("unexpected setup state from admin")
	}
	return nil
}

func (s state) start() error {
	if err := s.code("prepare"); err != nil {
		return err
	}
	out, err := s.command("ps", "--status", "running", "-q", "sftpgo").Output()
	if err != nil {
		return fmt.Errorf("checking sftpgo: %w", err)
	}
	if len(strings.TrimSpace(string(out))) == 0 {
		if err = s.compose("run", "--rm", "-T", "--no-deps", "init"); err != nil {
			return err
		}
	}
	if err = s.compose("up", "-d", "--wait", "sftpgo"); err != nil {
		return err
	}
	if err = s.compose("run", "--rm", "-T", "--no-deps", "admin", "verify"); err != nil {
		return err
	}
	return s.compose("up", "-d", "--wait", "portal", "caddy")
}

func (s state) backup(name string) (err error) {
	path := filepath.Join(s.Data, "backups", name)
	if _, e := os.Lstat(path); !errors.Is(e, os.ErrNotExist) {
		return fmt.Errorf("cannot create %s. Check permissions or choose another name", path)
	}
	fmt.Println("Stopping Veldisk for a consistent backup. Wait until services restart.")
	defer func() {
		err = errors.Join(err, s.compose("up", "-d", "--wait", "sftpgo", "portal", "caddy"))
	}()
	if err = s.compose("stop", "caddy", "portal", "sftpgo"); err != nil {
		return err
	}
	if err = s.compose("run", "--rm", "-T", "--no-deps", "admin", "backup", name); err != nil {
		return err
	}
	fmt.Printf("Keep this backup private and copy it off the host: %s\n", path)
	return nil
}

func (s state) change(cmd string, o options) error {
	next := s
	if cmd == "rollback" {
		if s.Previous.ID == "" {
			return errors.New("no previous release recorded")
		}
		next.Current = s.Previous
		if err := next.check(o); err != nil {
			return err
		}
	} else {
		if o.bundle != "" && o.sha == "" {
			return errors.New("update requires --sha256 for a local bundle")
		}
		rel, err := stage(o)
		if err != nil {
			return err
		}
		next.Current = rel
		if err := next.config(); err != nil {
			return err
		}
	}
	next.Previous = s.Current
	// Keep old release paths active in state.json until the new stack is healthy.
	if err := next.start(); err != nil {
		fmt.Fprintln(os.Stderr, "Could not activate candidate, restarting previous release")
		return errors.Join(err, s.start())
	}
	if err := next.save(); err != nil {
		return errors.Join(err, s.start())
	}
	if cmd == "update" {
		return next.persistCLI()
	}
	return nil
}

func (s state) describe() {
	fmt.Printf("Veldisk %s\nInstallation %s\nData %s\nHTTPS proxy %s\n", s.Current.ID, s.dir, s.Data, s.Proxy)
	s.instructions()
}

func (s state) instructions() {
	if s.Proxy != "caddy" {
		fmt.Printf("Terminate TLS for %s on the host. Forward all paths and WebDAV methods to http://127.0.0.1:%d preserving Host. Allow large uploads. A proxy container needs host networking for loopback.\n", s.Domain, s.Port)
		switch s.Proxy {
		case "nginx":
			fmt.Printf("In your HTTPS server block:\nlocation / {\n  client_max_body_size 0;\n  proxy_request_buffering off;\n  proxy_http_version 1.1;\n  proxy_set_header Host $host;\n  proxy_set_header X-Forwarded-For $remote_addr;\n  proxy_pass http://127.0.0.1:%d;\n}\n", s.Port)
		case "traefik":
			fmt.Printf("Use the file provider with your existing TLS resolver and HTTPS entry point:\nhttp:\n  routers:\n    veldisk:\n      rule: \"Host(%c%s%c)\"\n      entryPoints: [websecure]\n      tls: {}\n      service: veldisk\n  services:\n    veldisk:\n      loadBalancer:\n        servers:\n          - url: http://127.0.0.1:%d\n", 96, s.Domain, 96, s.Port)
		}
	} else {
		fmt.Printf("Allow inbound TCP 80 and 443 for %s. The first TLS certificate may take a few minutes.\n", s.Domain)
	}
	fmt.Printf("Portal https://%s/space/\n", s.Domain)
}
