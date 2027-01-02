package main

import (
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path"
	"path/filepath"
	"regexp"
	"strings"
)

var (
	archiveName = regexp.MustCompile("^[A-Za-z0-9][A-Za-z0-9._-]{0,112}\\.tar$")
	domainName  = regexp.MustCompile("^([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\\.)+[a-z]([a-z0-9-]{0,61}[a-z0-9])?$")
	pathName    = regexp.MustCompile("^/[a-zA-Z0-9._/-]+$")
	relName     = regexp.MustCompile("^[0-9]+\\.[0-9]+\\.[0-9]+-[a-zA-Z0-9]+$")
	hexID       = regexp.MustCompile("^[0-9a-f]{32}$")
)

type release struct {
	ID     string
	Layout int
	Digest string
}
type state struct {
	dir                                  string
	Domain, Data, Proxy, Volume, Restore string
	Port                                 int
	Current, Previous                    release
}

func token() (string, error) {
	var b [16]byte
	_, err := rand.Read(b[:])
	return hex.EncodeToString(b[:]), err
}

func absolute(p string) (string, error) {
	v, err := filepath.Abs(p)
	if err != nil || !pathName.MatchString(v) {
		return "", fmt.Errorf("unsafe path %q. Use a dedicated directory without spaces", p)
	}
	return v, nil
}

func checkDir(p string) error {
	real, err := filepath.EvalSymlinks(p)
	if err != nil {
		return err
	}
	d, err := os.Stat(p)
	if err != nil {
		return err
	}
	if real != p || !d.IsDir() || d.Mode().Perm()&0022 != 0 || !owned(d) {
		return fmt.Errorf("use a dedicated directory owned by this user, without symlinks or group/world write access: %s", p)
	}
	return nil
}

func newState(o options) (state, error) {
	s := state{dir: o.dir, Domain: strings.ToLower(strings.TrimSpace(o.domain)), Proxy: o.proxy, Port: o.port}
	if s.Proxy == "" {
		s.Proxy = "caddy"
	}
	if s.Port == 0 {
		s.Port = 19843
	}
	if s.Proxy == "caddy" && o.port != 0 {
		return s, errors.New("--http-port is only for nginx, traefik or external")
	}
	if o.data == "" {
		o.data = filepath.Join(o.dir, "data")
	}
	var err error
	s.Data, err = absolute(o.data)
	if err != nil {
		return s, err
	}
	s.Volume, err = token()
	if err != nil {
		return s, err
	}
	return s, s.validate()
}

func (s state) validate() error {
	if !domainName.MatchString(s.Domain) || len(s.Domain) > 253 {
		return errors.New("expected a domain such as drive.example.org, without a scheme, port or path")
	}
	switch s.Proxy {
	case "caddy", "nginx", "traefik", "external":
	default:
		return fmt.Errorf("unknown proxy %q", s.Proxy)
	}
	if s.Port < 1 || s.Port > 65535 {
		return errors.New("invalid HTTP port")
	}
	if !pathName.MatchString(s.Data) || path.Clean(s.Data) != s.Data || s.Data == s.dir || strings.HasPrefix(s.dir, s.Data+"/") || strings.HasPrefix(s.Data+"/", path.Join(s.dir, "releases")+"/") {
		return errors.New("choose a separate data directory")
	}
	if !hexID.MatchString(s.Volume) || s.Restore != "" && !archiveName.MatchString(s.Restore) {
		return errors.New("invalid volume or archive in state.json")
	}
	return nil
}

func (s state) marker() string { return filepath.Join(s.Data, ".veldisk-volume") }
func (s state) newVolume(restore bool, archive string) error {
	for _, file := range []string{"compose.yaml", ".env", "veldisk"} {
		if _, err := os.Lstat(filepath.Join(s.dir, file)); !errors.Is(err, os.ErrNotExist) {
			return fmt.Errorf("would conflict with an existing installation. Use a fresh --dir without %s", file)
		}
	}
	if err := os.MkdirAll(s.Data, 0700); err != nil {
		return err
	}
	if err := checkDir(s.Data); err != nil {
		return err
	}
	entries, err := os.ReadDir(s.Data)
	if err != nil {
		return err
	}
	if restore {
		if len(entries) != 1 || entries[0].Name() != "backups" || !entries[0].IsDir() {
			return errors.New("restore requires a fresh data directory containing only backups/")
		}
		f, err := os.Lstat(filepath.Join(s.Data, "backups", archive))
		if err != nil {
			return err
		}
		if !f.Mode().IsRegular() {
			return errors.New("expected regular backup file")
		}
	} else if len(entries) > 0 {
		return errors.New("storage is not empty. Check --data and the original --dir")
	}
	return checkSpace(s.Data)
}

func (s state) claim() error {
	f, err := os.OpenFile(s.marker(), os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
	if err != nil {
		return err
	}
	_, err = fmt.Fprintln(f, s.Volume)
	return errors.Join(err, f.Close())
}

func (s state) check(o options) error {
	if err := s.validate(); err != nil {
		return err
	}
	if !relName.MatchString(s.Current.ID) || s.Current.Layout != layout {
		return errors.New("incompatible installation. Check the release and data layout")
	}
	if o.domain != "" && !strings.EqualFold(o.domain, s.Domain) || o.proxy != "" && o.proxy != s.Proxy || o.port != 0 && o.port != s.Port {
		return errors.New("settings differ from the existing installation")
	}
	if o.data != "" {
		p, err := absolute(o.data)
		if err != nil || p != s.Data {
			return errors.New("data path differs from the existing volume")
		}
	}
	if err := checkDir(s.Data); err != nil {
		return err
	}
	marker, err := os.ReadFile(s.marker())
	if err != nil || strings.TrimSpace(string(marker)) != s.Volume {
		return errors.New("missing or different volume marker. Verify the storage mount before continuing")
	}
	if err := checkDir(s.path()); err != nil {
		return err
	}
	env, err := os.ReadFile(filepath.Join(s.path(), ".env"))
	if err != nil || string(env) != s.env() {
		return errors.New("release .env differs from recorded settings")
	}
	return s.verifyRelease()
}

func load(dir string) (state, error) {
	s := state{dir: dir}
	b, err := os.ReadFile(filepath.Join(dir, "state.json"))
	if err != nil {
		return s, err
	}
	err = json.Unmarshal(b, &s)
	return s, err
}

func atomicWrite(dest string, src io.Reader, mode os.FileMode) error {
	f, err := os.CreateTemp(filepath.Dir(dest), ".tmp-*")
	if err != nil {
		return err
	}
	defer os.Remove(f.Name())
	if _, err = io.Copy(f, src); err == nil {
		err = f.Chmod(mode)
	}
	if err == nil {
		err = f.Sync()
	}
	if err = errors.Join(err, f.Close()); err != nil {
		return err
	}
	return os.Rename(f.Name(), dest)
}

func (s state) save() error {
	b, err := json.MarshalIndent(s, "", "  ")
	if err != nil {
		return err
	}
	return atomicWrite(filepath.Join(s.dir, "state.json"), strings.NewReader(string(b)+"\n"), 0600)
}
func (s state) persistCLI() error {
	path, err := os.Executable()
	if err != nil {
		return err
	}
	dst := filepath.Join(s.dir, "veldisk")
	if path == dst {
		return nil
	}
	f, err := os.Open(path)
	if err != nil {
		return err
	}
	defer f.Close()
	return atomicWrite(dst, f, 0755)
}
func (s state) path() string { return filepath.Join(s.dir, "releases", s.Current.ID) }
func (s state) env() string {
	v, _, _ := strings.Cut(s.Current.ID, "-")
	subnet, _ := hex.DecodeString(s.Volume[:2])
	net := fmt.Sprintf("172.30.%d.", 16+int(subnet[0])%224)
	network := fmt.Sprintf("SPACE_SUBNET=%[1]s0/28\nSPACE_GATEWAY=%[1]s1\nSPACE_CADDY_IP=%[1]s2\nSPACE_SFTPGO_IP=%[1]s3\nSPACE_PORTAL_IP=%[1]s4\n", net)
	return network + fmt.Sprintf("SPACE_DOMAIN=%s\nSPACE_DATA=%s\nSPACE_HTTP_PORT=%d\nSPACE_PORTAL_IMAGE=ghcr.io/1atex/veldisk-portal:%s\nSPACE_ADMIN_IMAGE=ghcr.io/1atex/veldisk-admin:%s\n", s.Domain, s.Data, s.Port, v, v)
}
