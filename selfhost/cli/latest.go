package main

import (
	"bytes"
	"crypto/sha256"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"regexp"
	"strconv"
	"strings"
)

const latestAPI = "https://api.github.com/repos/1atex/Space/releases/latest"
const releaseURL = "https://github.com/1atex/Space/releases/download/"

var semver = regexp.MustCompile("^(0|[1-9][0-9]{0,8})[.](0|[1-9][0-9]{0,8})[.](0|[1-9][0-9]{0,8})$")

func compareVersions(a, b string) (int, error) {
	if !semver.MatchString(a) || !semver.MatchString(b) {
		return 0, errors.New("expected a stable numbered release")
	}
	x, y := strings.Split(a, "."), strings.Split(b, ".")
	for i := range x {
		n, _ := strconv.Atoi(x[i])
		m, _ := strconv.Atoi(y[i])
		if n != m {
			return n - m, nil
		}
	}
	return 0, nil
}
func (s state) version() string { v, _, _ := strings.Cut(s.Current.ID, "-"); return v }

func readSmall(url string) ([]byte, error) {
	r, err := fetch(url)
	if err != nil {
		return nil, err
	}
	defer r.Close()
	data, err := io.ReadAll(io.LimitReader(r, (1<<20)+1))
	if len(data) > 1<<20 {
		return nil, errors.New("release metadata is too large")
	}
	return data, err
}

func (s state) latest(o options) error {
	data, err := readSmall(latestAPI)
	if err != nil {
		return err
	}
	var release struct {
		Tag               string `json:"tag_name"`
		Draft, Prerelease bool
	}
	if json.Unmarshal(data, &release) != nil || release.Draft || release.Prerelease || !strings.HasPrefix(release.Tag, "v") {
		return errors.New("invalid public release metadata")
	}
	target := strings.TrimPrefix(release.Tag, "v")
	cmp, err := compareVersions(target, s.version())
	if err != nil {
		return err
	}
	if cmp <= 0 {
		fmt.Printf("Installed %s, latest stable %s. No upgrade available.\n", s.version(), target)
		if o.plan {
			if o.localProbe && s.Proxy == "caddy" {
				return errors.New("--local-probe requires an external TLS proxy")
			}
			if err := s.checkPublic(o.localProbe); err != nil {
				return err
			}
			err = s.waitIdle(o)
		}
		return err
	}
	base := releaseURL + release.Tag + "/"
	sums, err := readSmall(base + "SHA256SUMS.txt")
	if err != nil {
		return err
	}
	hash, err := checksum(string(sums), "install.sh")
	if err != nil {
		return err
	}
	script, err := readSmall(base + "install.sh")
	if err != nil {
		return err
	}
	if hash != fmt.Sprintf("%x", sha256.Sum256(script)) {
		return errors.New("release installer checksum mismatch")
	}
	args := []string{"-s", "--", "update", "--dir", s.dir, "--wait", o.wait.String()}
	if o.plan {
		args = append(args, "--plan")
	}
	if o.localProbe {
		args = append(args, "--local-probe")
	}
	c := exec.Command("sh", args...)
	c.Stdin = bytes.NewReader(script)
	c.Stderr = os.Stderr
	c.Stdout = os.Stdout
	return c.Run()
}
