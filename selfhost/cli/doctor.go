package main

import (
	"context"
	"errors"
	"fmt"
	"net"
	"net/http"
	"os"
	"strings"
	"time"
)

func (s state) checkPorts() error {
	addrs := []string{":80", ":443"}
	if s.Proxy != "caddy" {
		addrs = []string{fmt.Sprintf("127.0.0.1:%d", s.Port)}
	}
	for _, addr := range addrs {
		l, err := net.Listen("tcp4", addr)
		if err != nil {
			// A non-root user may still publish low ports through Docker.
			if errors.Is(err, os.ErrPermission) && s.Proxy == "caddy" {
				continue
			}
			return fmt.Errorf("TCP %s unavailable. Use --proxy external with a free --http-port: %w", addr, err)
		}
		l.Close()
	}
	return nil
}

func (s state) dns() error {
	ctx, cancel := context.WithTimeout(context.Background(), 4*time.Second)
	defer cancel()
	ips, err := net.DefaultResolver.LookupHost(ctx, s.Domain)
	if err != nil {
		fmt.Fprintf(os.Stderr, "DNS for %s is not ready: %v\n", s.Domain, err)
		return err
	}
	fmt.Printf("DNS %s resolves to %s\n", s.Domain, strings.Join(ips, ", "))
	return nil
}

func (s state) probe(method, path string, expected int) error {
	return s.requestProbe(method, path, expected, false)
}
func (s state) requestProbe(method, path string, expected int, local bool) error {
	origin := "https://" + s.Domain
	if local {
		origin = fmt.Sprintf("http://127.0.0.1:%d", s.Port)
	}
	req, err := http.NewRequest(method, origin+path, nil)
	if err != nil {
		return err
	}
	req.Host = s.Domain
	if method == "PROPFIND" {
		req.Header.Set("Depth", "0")
	}
	client := &http.Client{Timeout: 10 * time.Second, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}
	res, err := client.Do(req)
	if err != nil {
		return err
	}
	res.Body.Close()
	if method == "GET" && res.TLS != nil && len(res.TLS.PeerCertificates) > 0 {
		fmt.Printf("TLS certificate expires %s\n", res.TLS.PeerCertificates[0].NotAfter.UTC().Format(time.RFC3339))
	}
	fmt.Printf("%s %s %s returned %d\n", req.URL.Scheme, method, path, res.StatusCode)
	if res.StatusCode != expected {
		return fmt.Errorf("%s %s expected %d, received %d", method, path, expected, res.StatusCode)
	}
	return nil
}

func (s state) doctor() error {
	s.describe()
	errs := []error{checkSpace(s.Data), s.compose("--profile", "maintenance", "config", "--quiet"), s.compose("ps", "-a")}
	out, err := s.command("ps", "--status", "running", "--services").Output()
	if err != nil {
		errs = append(errs, err)
	} else {
		running := map[string]bool{}
		for _, v := range strings.Fields(string(out)) {
			running[v] = true
		}
		for _, name := range []string{"sftpgo", "portal", "caddy"} {
			if !running[name] {
				errs = append(errs, fmt.Errorf("%s is not running", name))
			}
		}
	}
	if err = s.dns(); err != nil {
		errs = append(errs, err)
	} else {
		errs = append(errs, s.probe("GET", "/space/landing.html", 200), s.probe("HEAD", "/space/Space.exe", 200), s.probe("PROPFIND", "/", 401))
	}
	if err = errors.Join(errs...); err == nil {
		fmt.Println("All checks passed")
	} else {
		fmt.Printf("Check service logs with %s/veldisk logs. Verify public DNS, TLS and that the proxy forwards WebDAV methods and /space/ unchanged.\n", s.dir)
	}
	return err
}
