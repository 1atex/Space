package main

import (
	"archive/tar"
	"bytes"
	"compress/gzip"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestSettings(t *testing.T) {
	base := state{Domain: "drive.example.org", Proxy: "caddy", Port: 19843, Data: "/srv/veldisk", dir: "/opt/veldisk", Volume: strings.Repeat("a", 32)}
	if err := base.validate(); err != nil {
		t.Fatal(err)
	}
	for _, d := range []string{"localhost", "https://my.domain", "drive.example.org:80", "-a.example", "drive.example\nEVIL=1", "example..com", "127.0.0.1"} {
		s := base
		s.Domain = d
		if s.validate() == nil {
			t.Errorf("accepted domain %q", d)
		}
	}
	for _, p := range []string{"/opt/veldisk", "/", "/opt", "/srv/veldisk:ro", "/srv/../etc", "/srv/$DATA"} {
		s := base
		s.Data = p
		if s.validate() == nil {
			t.Errorf("accepted path %q", p)
		}
	}
	for _, name := range []string{"/etc/foo.tar", "..", "../etc.tar", "archive.tar.gz", "-x.tar"} {
		if archiveName.MatchString(name) {
			t.Errorf("accepted archive name %q", name)
		}
	}
}

func TestPrompt(t *testing.T) {
	o := options{dir: "/opt/veldisk"}
	if err := o.prompt(strings.NewReader("drive.test\n\nnginx\n")); err != nil {
		t.Fatal(err)
	}
	if o.domain != "drive.test" || o.data != filepath.Join(o.dir, "data") || o.proxy != "nginx" {
		t.Fatal(o)
	}
	noInput := options{unattended: true}
	if noInput.prompt(strings.NewReader("")) == nil {
		t.Fatal("missing --domain accepted")
	}
}

func TestChecksum(t *testing.T) {
	hash := strings.Repeat("b", 64)
	list := hash + "  " + bundleName + ".old\n" + strings.ToUpper(hash) + " *" + bundleName + "\r\n"
	if actual, err := checksum(list, bundleName); err != nil || actual != hash {
		t.Fatal(actual, err)
	}
	if _, err := checksum(list, "missing"); err == nil {
		t.Fatal("wrong asset accepted")
	}
}

func fixture(t *testing.T, extra string, kind byte) []byte {
	t.Helper()
	var b bytes.Buffer
	gz := gzip.NewWriter(&b)
	tw := tar.NewWriter(gz)
	for _, file := range []string{"./compose.yaml", "external.yaml", "Caddyfile", "Caddyfile.external", "downloads/Space.exe"} {
		if err := tw.WriteHeader(&tar.Header{Name: file, Size: 1, Typeflag: tar.TypeReg}); err != nil {
			t.Fatal(err)
		}
		if _, err := tw.Write([]byte("X")); err != nil {
			t.Fatal(err)
		}
	}
	if err := tw.WriteHeader(&tar.Header{Name: "VERSION", Size: int64(len(version)), Typeflag: tar.TypeReg}); err != nil {
		t.Fatal(err)
	}
	if _, err := tw.Write([]byte(version)); err != nil {
		t.Fatal(err)
	}
	if extra != "" {
		if err := tw.WriteHeader(&tar.Header{Name: extra, Typeflag: kind}); err != nil {
			t.Fatal(err)
		}
	}
	if err := tw.Close(); err != nil {
		t.Fatal(err)
	}
	if err := gz.Close(); err != nil {
		t.Fatal(err)
	}
	return b.Bytes()
}

func TestBundle(t *testing.T) {
	dir := t.TempDir()
	if err := unpack(bytes.NewReader(fixture(t, "", 0)), dir); err != nil {
		t.Fatal(err)
	}
	if b, err := os.ReadFile(filepath.Join(dir, "downloads", "Space.exe")); err != nil || string(b) != "X" {
		t.Fatal(err)
	}
	for _, test := range []struct {
		name string
		kind byte
	}{
		{"../escape", tar.TypeReg}, {"./compose.yaml", tar.TypeReg}, {"LICENSE", tar.TypeSymlink}, {"extra", tar.TypeDir}, {"VERSION", tar.TypeReg},
	} {
		if unpack(bytes.NewReader(fixture(t, test.name, test.kind)), t.TempDir()) == nil {
			t.Errorf("accepted %q", test.name)
		}
	}
	bad := fixture(t, "", 0)
	if unpack(bytes.NewReader(bad[:len(bad)-1]), t.TempDir()) == nil {
		t.Fatal("truncated archive accepted")
	}
}

func TestReleaseOrder(t *testing.T) {
	for _, input := range []string{"0.2.3-beta", "0.01.3", "v1.0.0", "0.21", "3.4.5.bad", "1.0.0/../x"} {
		if _, err := compareVersions(input, version); err == nil {
			t.Errorf("accepted %q", input)
		}
	}
	if n, err := compareVersions("0.100.0", "0.21.0"); err != nil || n <= 0 {
		t.Fatal(n, err)
	}
	if n, err := compareVersions("0.21.0", "1.0.0"); err != nil || n >= 0 {
		t.Fatal(n, err)
	}
	if n, err := compareVersions(version, version); err != nil || n != 0 {
		t.Fatal(n, err)
	}
}
