// Command veldisk manages a local Linux Docker Compose installation.
package main

import (
	"bufio"
	"errors"
	"flag"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"time"
)

const version = "0.23.0"
const layout = 1

type options struct {
	dir, domain, data, proxy, archive, bundle, sha string
	port                                           int
	wait                                           time.Duration
	plan, localProbe, unattended, follow           bool
}

func usage() {
	fmt.Println("Veldisk " + version + "\n  veldisk install [--domain drive.example.org] [--data /srv/veldisk] [--proxy caddy|nginx|traefik|external] [--http-port 19843]\n  veldisk status | doctor | setup-code | logs [--follow]\n  veldisk backup [--archive name.tar]\n  veldisk restore --archive name.tar --domain drive.example.org --data /srv/new-volume\n  veldisk update [--plan] [--wait 5m] [--bundle local.tar.gz] | rollback\nAll commands accept --dir PATH. Run COMMAND --help for details.")
}

func parse(cmd string, args []string) (o options, err error) {
	fs := flag.NewFlagSet(cmd, flag.ContinueOnError)
	fs.StringVar(&o.dir, "dir", "", "installation directory (default /opt/veldisk or ~/.local/share/veldisk)")
	switch cmd {
	case "install", "restore", "update":
		fs.StringVar(&o.bundle, "bundle", "", "trusted local server archive from this CLI's release")
		fs.StringVar(&o.sha, "sha256", "", "expected SHA-256 of local server archive")
		if cmd != "update" {
			fs.StringVar(&o.domain, "domain", "", "public DNS name without scheme or path")
			fs.StringVar(&o.data, "data", "", "dedicated empty directory (default DIR/data)")
			fs.StringVar(&o.proxy, "proxy", "", "caddy (default), nginx, traefik or external")
			fs.IntVar(&o.port, "http-port", 0, "loopback HTTP port for external TLS proxy (default 19843)")
			fs.BoolVar(&o.unattended, "non-interactive", false, "require --domain for new installations")
		}
	case "backup", "logs", "rollback", "doctor", "status", "setup-code":
	default:
		return o, fmt.Errorf("unknown command %q", cmd)
	}
	if cmd == "backup" || cmd == "restore" {
		fs.StringVar(&o.archive, "archive", "", "file name inside DATA/backups, ending in .tar")
	}
	if cmd == "update" || cmd == "rollback" {
		fs.BoolVar(&o.plan, "plan", false, "check readiness without changing the stack")
		fs.DurationVar(&o.wait, "wait", 5*time.Minute, "maximum time to wait for active transfers (0 to fail immediately)")
		fs.BoolVar(&o.localProbe, "local-probe", false, "test a loopback proxy without checking public DNS or TLS")
	}
	if cmd == "logs" {
		fs.BoolVar(&o.follow, "follow", false, "follow new log entries")
	}
	if err = fs.Parse(args); err != nil {
		return
	}
	if o.wait < 0 {
		return o, errors.New("negative wait time")
	}
	if fs.NArg() > 0 {
		return o, fmt.Errorf("unexpected argument %q", fs.Arg(0))
	}
	if cmd == "backup" && o.archive == "" {
		o.archive = time.Now().UTC().Format("veldisk-20060102-150405.tar")
	}
	if (cmd == "backup" || cmd == "restore") && !archiveName.MatchString(o.archive) {
		return o, errors.New("use --archive NAME.tar without directories")
	}
	if o.dir == "" {
		exe, e := os.Executable()
		if e != nil {
			return o, e
		}
		if _, e = os.Stat(filepath.Join(filepath.Dir(exe), "state.json")); e == nil {
			o.dir = filepath.Dir(exe)
		} else if os.Geteuid() == 0 {
			o.dir = "/opt/veldisk"
		} else {
			home, e := os.UserHomeDir()
			if e != nil {
				return o, e
			}
			o.dir = filepath.Join(home, ".local/share/veldisk")
		}
	}
	o.dir, err = absolute(o.dir)
	return
}

func (o *options) prompt(in io.Reader) error {
	if o.domain != "" {
		return nil
	}
	if o.unattended {
		return errors.New("--domain is required")
	}
	r := bufio.NewReader(in)
	ask := func(label string, value *string, fallback string) error {
		if *value != "" {
			return nil
		}
		fmt.Printf("%s [%s] > ", label, fallback)
		line, err := r.ReadString('\n')
		if err != nil && len(line) == 0 {
			return fmt.Errorf("no input for %s. Pass --domain for unattended mode", label)
		}
		*value = strings.TrimSpace(line)
		if *value == "" {
			*value = fallback
		}
		return nil
	}
	if err := ask("Public domain", &o.domain, "drive.example.org required"); err != nil {
		return err
	}
	if err := ask("Empty storage directory", &o.data, filepath.Join(o.dir, "data")); err != nil {
		return err
	}
	return ask("HTTPS proxy (caddy/nginx/traefik/external)", &o.proxy, "caddy")
}

func run(cmd string, args []string) error {
	o, err := parse(cmd, args)
	if err != nil {
		return err
	}
	freshOK := cmd == "install" || cmd == "restore"
	if freshOK {
		if err := os.MkdirAll(o.dir, 0700); err != nil {
			return err
		}
	}
	if err := checkDir(o.dir); err != nil {
		return err
	}
	if cmd == "update" && o.bundle == "" {
		if o.sha != "" {
			return errors.New("--sha256 requires --bundle")
		}
		s, err := load(o.dir)
		if err != nil {
			return fmt.Errorf("no readable package installation in %s, check --dir: %w", o.dir, err)
		}
		if err = s.check(o); err != nil {
			return err
		}
		if err = s.dockerCheck(); err != nil {
			return err
		}
		return s.latest(o)
	}
	if cmd != "logs" && cmd != "status" && cmd != "doctor" {
		unlock, err := lock(o.dir)
		if err != nil {
			return err
		}
		defer unlock()
	}
	s, err := load(o.dir)
	fresh := errors.Is(err, os.ErrNotExist)
	if err != nil && !fresh {
		return err
	}
	if fresh && !freshOK {
		return fmt.Errorf("no installation in %s. Check --dir", o.dir)
	}
	if !fresh {
		if cmd == "restore" {
			return errors.New("restore requires a new --dir and a clean data volume containing backups/")
		}
		if err := s.check(o); err != nil {
			return err
		}
	}
	if fresh {
		if err := o.prompt(os.Stdin); err != nil {
			return err
		}
		s, err = newState(o)
		if err != nil {
			return err
		}
	}
	if err := s.dockerCheck(); err != nil {
		return err
	}
	if fresh {
		if err := s.newVolume(cmd == "restore", o.archive); err != nil {
			return err
		}
		if err := s.checkPorts(); err != nil {
			return err
		}
		s.dns()
		rel, err := stage(o)
		if err != nil {
			return err
		}
		s.Current = rel
		if err = s.config(); err != nil {
			return err
		}
		if err = s.claim(); err != nil {
			return err
		}
		if cmd == "restore" {
			s.Restore = o.archive
		}
		if err = s.save(); err != nil {
			return err
		}
	}
	if s.Restore != "" {
		if cmd != "restore" && cmd != "install" {
			return errors.New("incomplete restore. Run install to retry")
		}
		if err := s.compose("run", "--rm", "-T", "--no-deps", "admin", "restore", s.Restore); err != nil {
			return err
		}
		s.Restore = ""
		if err = s.save(); err != nil {
			return err
		}
	}
	switch cmd {
	case "install", "restore":
		if _, err := os.Stat(filepath.Join(s.dir, "veldisk")); errors.Is(err, os.ErrNotExist) {
			if err := s.persistCLI(); err != nil {
				return err
			}
		}
		if err := s.start(); err != nil {
			return err
		}
		fmt.Printf("Manage with %s status\n", filepath.Join(o.dir, "veldisk"))
		s.instructions()
	case "status":
		s.describe()
		return s.compose("ps", "-a")
	case "doctor":
		return s.doctor()
	case "setup-code":
		return s.code("reset-code")
	case "logs":
		a := []string{"logs", "--tail", "100"}
		if o.follow {
			a = append(a, "--follow")
		}
		return s.compose(a...)
	case "backup":
		return s.backup(o.archive)
	case "rollback", "update":
		return s.change(cmd, o)
	}
	return nil
}

func main() {
	if len(os.Args) < 2 || os.Args[1] == "help" || os.Args[1] == "--help" {
		usage()
		return
	}
	if os.Args[1] == "version" || os.Args[1] == "--version" {
		fmt.Println(version)
		return
	}
	if runtime.GOOS != "linux" {
		fmt.Fprintln(os.Stderr, "Veldisk server requires Linux")
		os.Exit(1)
	}
	if err := run(os.Args[1], os.Args[2:]); err != nil && !errors.Is(err, flag.ErrHelp) {
		fmt.Fprintln(os.Stderr, "veldisk:", err)
		os.Exit(1)
	}
}
