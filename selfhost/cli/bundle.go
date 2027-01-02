package main

import (
	"archive/tar"
	"compress/gzip"
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"time"
)

const maxBundle = 96 << 20
const assets = "https://github.com/1atex/Space/releases/download/v" + version + "/"
const bundleName = "Veldisk-server-" + version + ".tar.gz"

func checksum(list, name string) (string, error) {
	for _, line := range strings.Split(list, "\n") {
		f := strings.Fields(line)
		if len(f) == 2 && strings.TrimPrefix(f[1], "*") == name {
			if b, err := hex.DecodeString(f[0]); err == nil && len(b) == sha256.Size {
				return strings.ToLower(f[0]), nil
			}
		}
	}
	return "", fmt.Errorf("no valid SHA-256 for %s", name)
}

func download(name string) (io.ReadCloser, error) { return fetch(assets + name) }
func fetch(url string) (io.ReadCloser, error) {
	c := &http.Client{Timeout: 10 * time.Minute, CheckRedirect: func(req *http.Request, via []*http.Request) error {
		if req.URL.Scheme != "https" || len(via) > 6 {
			return errors.New("unexpected release redirect")
		}
		return nil
	}}
	res, err := c.Get(url)
	if err != nil {
		return nil, err
	}
	if res.StatusCode != http.StatusOK {
		res.Body.Close()
		return nil, fmt.Errorf("%s returned %s", url, res.Status)
	}
	return res.Body, nil
}

func source(o options) (io.ReadCloser, string, error) {
	if o.bundle != "" {
		f, err := os.Open(o.bundle)
		return f, strings.ToLower(o.sha), err
	}
	if o.sha != "" {
		return nil, "", errors.New("--sha256 requires --bundle")
	}
	list, err := download("SHA256SUMS.txt")
	if err != nil {
		return nil, "", err
	}
	defer list.Close()
	b, err := io.ReadAll(io.LimitReader(list, 1<<20))
	if err != nil {
		return nil, "", err
	}
	expected, err := checksum(string(b), bundleName)
	if err != nil {
		return nil, "", err
	}
	r, err := download(bundleName)
	return r, expected, err
}

func stage(o options) (rel release, err error) {
	src, expected, err := source(o)
	if err != nil {
		return rel, err
	}
	defer src.Close()
	f, err := os.CreateTemp(o.dir, ".bundle-*")
	if err != nil {
		return rel, err
	}
	defer os.Remove(f.Name())
	defer f.Close()
	h := sha256.New()
	size, err := io.Copy(io.MultiWriter(f, h), io.LimitReader(src, maxBundle+1))
	if err != nil {
		return rel, err
	}
	if size > maxBundle {
		return rel, errors.New("server bundle too large")
	}
	if expected != "" && hex.EncodeToString(h.Sum(nil)) != expected {
		return rel, errors.New("server bundle checksum mismatch")
	}
	if _, err = f.Seek(0, 0); err != nil {
		return rel, err
	}
	root := filepath.Join(o.dir, "releases")
	if err = os.MkdirAll(root, 0700); err != nil {
		return rel, err
	}
	if err = checkDir(root); err != nil {
		return rel, err
	}
	dir, err := os.MkdirTemp(root, version+"-")
	if err != nil {
		return rel, err
	}
	defer func() {
		if err != nil {
			os.RemoveAll(dir)
		}
	}()
	if err = unpack(f, dir); err != nil {
		return rel, err
	}
	digest, err := releaseDigest(dir)
	if err != nil {
		return rel, err
	}
	return release{ID: filepath.Base(dir), Layout: layout, Digest: digest}, nil
}

func unpack(src io.Reader, dir string) error {
	allowed := map[string]bool{"compose.yaml": true, "external.yaml": true, "Caddyfile": true, "Caddyfile.external": true,
		"downloads/Space.exe": true, "README.md": false, "LICENSE": false, "VERSION": true, "nginx.conf": false, "traefik.yaml": false}
	gz, err := gzip.NewReader(src)
	if err != nil {
		return err
	}
	defer gz.Close()
	budget := &io.LimitedReader{R: gz, N: maxBundle}
	tr := tar.NewReader(budget)
	if err = os.Mkdir(filepath.Join(dir, "downloads"), 0755); err != nil {
		return err
	}
	if err = os.Chmod(filepath.Join(dir, "downloads"), 0755); err != nil {
		return err
	}
	for {
		h, err := tr.Next()
		if err == io.EOF {
			break
		}
		if err != nil {
			return err
		}
		name := strings.TrimPrefix(h.Name, "./")
		if h.Typeflag == tar.TypeDir && (name == "" || name == "." || strings.TrimSuffix(name, "/") == "downloads") {
			continue
		}
		required, ok := allowed[name]
		if !ok || h.Typeflag != tar.TypeReg || h.Size > maxBundle || required && h.Size <= 0 {
			return fmt.Errorf("unexpected or invalid bundle member %q", h.Name)
		}
		delete(allowed, name)
		if name == "VERSION" {
			b, err := io.ReadAll(io.LimitReader(tr, 64))
			if err != nil || strings.TrimSpace(string(b)) != version {
				return errors.New("CLI and bundle versions differ")
			}
			continue
		}
		if err = atomicWrite(filepath.Join(dir, name), tr, 0644); err != nil {
			return err
		}
	}
	if _, err = io.Copy(io.Discard, budget); err != nil {
		return err
	}
	if budget.N == 0 {
		return errors.New("expanded server bundle too large")
	}
	for name, required := range allowed {
		if required {
			return fmt.Errorf("missing %s", name)
		}
	}
	return nil
}

func releaseDigest(dir string) (string, error) {
	h := sha256.New()
	for _, name := range []string{"compose.yaml", "external.yaml", "Caddyfile", "Caddyfile.external", "downloads/Space.exe"} {
		p := filepath.Join(dir, name)
		info, err := os.Lstat(p)
		if err != nil {
			return "", err
		}
		if !info.Mode().IsRegular() || info.Size() > maxBundle {
			return "", fmt.Errorf("invalid release file %s", name)
		}
		f, err := os.Open(p)
		if err != nil {
			return "", err
		}
		fmt.Fprintf(h, "%s %d\n", name, info.Size())
		_, err = io.Copy(h, f)
		if err = errors.Join(err, f.Close()); err != nil {
			return "", err
		}
	}
	return hex.EncodeToString(h.Sum(nil)), nil
}

func (s state) verifyRelease() error {
	got, err := releaseDigest(s.path())
	if err != nil {
		return err
	}
	if got != s.Current.Digest {
		return errors.New("release files changed. Check the original server bundle before continuing")
	}
	return nil
}
