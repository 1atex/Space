package main

import (
	"bytes"
	"encoding/base64"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"os"

	"slices"
	"sort"
	"strings"
	"time"
)

// This client only talks to the configured administrator endpoint. Do not
// follow redirects or send admin credentials to an environment proxy.
var memberClient = &http.Client{
	Timeout:       25 * time.Second,
	Transport:     &http.Transport{IdleConnTimeout: 60 * time.Second, MaxIdleConnsPerHost: 8},
	CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse },
}

func memberEnv(k, def string) string {
	if v := os.Getenv(k); v != "" {
		return v
	}
	return def
}
func memberMark() string      { return memberEnv("SPACE_MANAGED_MARK", "Managed by Space") }
func memberAdminName() string { return memberEnv("SPACE_ADMIN_USER", "space-admin") }

type memberAdmin struct{ origin, auth string }

func (a *memberAdmin) request(method, path string, body, output any, optional bool) error {
	var reader io.Reader
	if body != nil {
		b, err := json.Marshal(body)
		if err != nil {
			return err
		}
		reader = bytes.NewReader(b)
	}
	req, err := http.NewRequest(method, a.origin+path, reader)
	if err != nil {
		return err
	}
	req.Header.Set("Authorization", a.auth)
	if body != nil {
		req.Header.Set("Content-Type", "application/json")
	}
	res, err := memberClient.Do(req)
	if err != nil {
		return err
	}
	defer res.Body.Close()
	if optional && res.StatusCode == 404 {
		return nil
	}
	if res.StatusCode != 200 && res.StatusCode != 201 {
		return memberUnavailable
	}
	if output == nil {
		_, err = io.Copy(io.Discard, io.LimitReader(res.Body, 1<<20))
		return err
	}
	return json.NewDecoder(io.LimitReader(res.Body, 32<<20)).Decode(output)
}

func memberLogin() (*memberAdmin, error) {
	secret, err := os.ReadFile("secrets/admin")
	if err != nil {
		return nil, err
	}
	plain := memberAdminName() + ":" + strings.TrimRight(string(secret), "\r\n")
	a := &memberAdmin{strings.TrimRight(memberEnv("SPACE_API", "http://127.0.0.1:19841/api/v2"), "/"), "Basic " + base64.StdEncoding.EncodeToString([]byte(plain))}
	var token struct {
		Access string `json:"access_token"`
	}
	if err = a.request("GET", "/token", nil, &token, false); err != nil || token.Access == "" {
		return nil, memberUnavailable
	}
	a.auth = "Bearer " + token.Access
	return a, nil
}

func (a *memberAdmin) logout() { _ = a.request("GET", "/logout", nil, nil, false) }

type memberBackend struct {
	Provider int `json:"provider"`
}
type memberFolder struct {
	Name        string        `json:"name"`
	Description string        `json:"description"`
	MappedPath  string        `json:"mapped_path"`
	Filesystem  memberBackend `json:"filesystem"`
	Used        int64         `json:"used_quota_size"`
}

func (a *memberAdmin) folder(id string) (int64, error) {
	var f memberFolder
	if err := a.request("GET", "/folders/"+id, nil, &f, true); err != nil {
		return 0, err
	}
	return max(0, f.Used), f.check(id)
}
func (f memberFolder) check(id string) error {
	if f.Description != memberMark() || f.MappedPath != "/srv/sftpgo/data/spaces/"+id || f.Filesystem.Provider != 0 {
		return memberMismatch
	}
	return nil
}

type memberMount struct {
	Name    string `json:"name"`
	Path    string `json:"virtual_path"`
	Quota   int64  `json:"quota_size"`
	Files   int64  `json:"quota_files"`
	Subpath string `json:"subpath,omitempty"`
}
type memberFilters struct {
	Web    []string `json:"web_client"`
	Expiry int      `json:"default_shares_expiration"`
}
type memberPolicy struct {
	Status      int                 `json:"status"`
	Permissions map[string][]string `json:"permissions"`
	Mounts      []memberMount       `json:"virtual_folders"`
	Filters     memberFilters       `json:"filters"`
}
type memberUser struct {
	memberPolicy
	ID          int64             `json:"id"`
	Name        string            `json:"username"`
	Description string            `json:"description"`
	Home        string            `json:"home_dir"`
	Expires     int64             `json:"expiration_date"`
	Groups      []json.RawMessage `json:"groups"`
	Filesystem  memberBackend     `json:"filesystem"`
	raw         []byte
}

func (a *memberAdmin) user(name string) (*memberUser, error) {
	var raw json.RawMessage
	if err := a.request("GET", "/users/"+name, nil, &raw, true); err != nil || len(raw) == 0 {
		return nil, err
	}
	var u memberUser
	if err := json.Unmarshal(raw, &u); err != nil {
		return nil, err
	}
	u.raw = raw
	return &u, nil
}
func (u *memberUser) managed(name, stamp string) bool {
	return u != nil && u.Name == name && (u.Description == memberMark() || stamp != "" && u.Description == stamp) &&
		u.Home == "/srv/sftpgo/data/homes/"+name && len(u.Groups) == 0 && u.Filesystem.Provider == 0
}

func memberExpected(c *memberConfig, name string, grants memberGrants, options []string) memberPolicy {
	p := memberPolicy{Permissions: map[string][]string{"/": {"list"}}, Mounts: []memberMount{}, Filters: memberFilters{Expiry: 7}}
	if len(grants) > 0 {
		p.Status = 1
	}
	for _, f := range c.Spaces {
		role := grants[f.ID]
		if role == "" {
			continue
		}
		rights := []string{"list", "download"}
		if role == "write" {
			rights = append(rights, "upload", "overwrite", "delete", "rename", "create_dirs", "copy", "chtimes")
		}
		p.Permissions["/"+f.Name] = rights
		p.Mounts = append(p.Mounts, memberMount{Name: f.ID, Path: "/" + f.Name, Quota: f.GiB << 30})
	}
	for _, opt := range options {
		if opt != "shares-disabled" {
			p.Filters.Web = append(p.Filters.Web, opt)
		}
	}
	if name != c.Owner {
		p.Filters.Web = append(p.Filters.Web, "shares-disabled")
	}
	return p
}

func (p memberPolicy) same(other memberPolicy) bool {
	if p.Status != other.Status || p.Filters.Expiry != other.Filters.Expiry || len(p.Mounts) != len(other.Mounts) || len(p.Permissions) != len(other.Permissions) {
		return false
	}
	sameSet := func(x, y []string) bool {
		x, y = slices.Clone(x), slices.Clone(y)
		slices.Sort(x)
		slices.Sort(y)
		return slices.Equal(slices.Compact(x), slices.Compact(y))
	}
	if !sameSet(p.Filters.Web, other.Filters.Web) {
		return false
	}
	for k, rights := range other.Permissions {
		if !sameSet(p.Permissions[k], rights) {
			return false
		}
	}
	actual := map[string]memberMount{}
	for _, v := range p.Mounts {
		actual[v.Name] = v
	}
	for _, v := range other.Mounts {
		if actual[v.Name] != v {
			return false
		}
	}
	return true
}

// Preserve unrelated SFTPGo fields on PUT, including account-specific filters.
// Existing password hashes must never be round-tripped or replaced.
func memberBody(name string, p memberPolicy, current *memberUser) (map[string]any, error) {
	body := map[string]any{}
	if current != nil {
		dec := json.NewDecoder(bytes.NewReader(current.raw))
		dec.UseNumber()
		if err := dec.Decode(&body); err != nil {
			return nil, err
		}
	}
	delete(body, "password")
	filters, _ := body["filters"].(map[string]any)
	if filters == nil {
		filters = map[string]any{}
	}
	filters["web_client"] = p.Filters.Web
	filters["default_shares_expiration"] = p.Filters.Expiry
	body["filters"] = filters
	body["username"] = name
	body["description"] = memberMark()
	body["home_dir"] = "/srv/sftpgo/data/homes/" + name
	body["status"] = p.Status
	body["permissions"] = p.Permissions
	body["virtual_folders"] = p.Mounts
	return body, nil
}

func (c *memberConfig) live(name string, u *memberUser) ([]map[string]any, error) {
	roles := c.users[name]
	if roles == nil || !u.managed(name, "") || u.Status != 1 || u.Expires != 0 && u.Expires <= time.Now().UnixMilli() {
		return nil, memberDenied
	}
	if !u.same(memberExpected(c, name, roles, nil)) {
		return nil, memberMismatch
	}
	return c.visibleFolders(roles), nil
}

func (c *memberConfig) visibleFolders(roles memberGrants) []map[string]any {
	folders := []map[string]any{}
	for _, s := range c.Spaces {
		if role := roles[s.ID]; role != "" {
			info := map[string]any{"id": s.ID, "name": s.Name, "role": role}
			workspaceFolderInfo(s, info)
			folders = append(folders, info)
		}
	}
	return folders
}
func (a *memberAdmin) details(c *memberConfig, name string) (map[string]any, error) {
	u, err := a.user(name)
	if err != nil {
		return nil, err
	}
	folders, err := c.live(name, u)
	if err != nil {
		return nil, err
	}
	var capacity int64
	limits := map[string]int64{}
	for _, s := range c.Spaces {
		limits[s.ID] = s.GiB << 30
	}
	var usage map[string]int64
	if len(folders) > 8 {
		usage, err = a.workspaceUsage(c.users[name])
		if err != nil {
			return nil, err
		}
	}
	for _, f := range folders {
		id := f["id"].(string)
		used, known := usage[id]
		if !known {
			used, err = a.folder(id)
		}
		if err != nil {
			return nil, err
		}
		f["usedBytes"] = used
		f["quotaBytes"] = limits[id]
		capacity += limits[id]
	}
	return map[string]any{"username": name, "owner": name == c.Owner, "folders": folders, "capacityBytes": capacity}, nil
}

func profile(username string) (map[string]any, error) {
	if !memberName.MatchString(username) {
		return nil, memberBadName
	}
	c, err := memberReadConfig()
	if err != nil {
		return memberSafe(nil, err)
	}
	a, err := memberLogin()
	if err != nil {
		return memberSafe(nil, err)
	}
	defer a.logout()
	out, err := a.details(c, username)
	if err == memberMismatch && username == c.Owner {
		// Repair a crash between mounting the new directory in SFTPGo and
		// atomically replacing access.json, including before owner-only routes.
		return memberSafe(memberWithStore(func(s *memberStore) (map[string]any, error) { return a.details(s.config, username) }))
	}
	return memberSafe(out, err)
}

func (a *memberAdmin) list(c *memberConfig) ([]map[string]any, error) {
	out := []map[string]any{}
	seen := map[string]bool{}
	for offset := 0; ; {
		var batch []memberUser
		if err := a.request("GET", fmt.Sprintf("/users?limit=100&offset=%d", offset), nil, &batch, false); err != nil {
			return nil, err
		}
		for i := range batch {
			u := &batch[i]
			if seen[u.Name] {
				return nil, memberMismatch
			}
			seen[u.Name] = true
			if c.users[u.Name] == nil || u.Status != 1 {
				continue
			}
			folders, err := c.live(u.Name, u)
			if err != nil {
				return nil, err
			}
			out = append(out, map[string]any{"username": u.Name, "owner": u.Name == c.Owner, "folders": folders})
		}
		if len(batch) < 100 {
			break
		}
		offset += len(batch)
	}
	sort.Slice(out, func(i, j int) bool {
		if out[i]["owner"] != out[j]["owner"] {
			return out[i]["owner"].(bool)
		}
		return out[i]["username"].(string) < out[j]["username"].(string)
	})
	return out, nil
}

// Retrieve quota and ownership in pages instead of issuing one request per
// participant. The small-user path still requests only visible folders.
func (a *memberAdmin) workspaceUsage(grants memberGrants) (map[string]int64, error) {
	output := map[string]int64{}
	for offset := 0; offset < 100000; {
		var batch []memberFolder
		if e := a.request("GET", fmt.Sprintf("/folders?limit=100&offset=%d", offset), nil, &batch, false); e != nil {
			return nil, e
		}
		for _, f := range batch {
			if grants[f.Name] == "" {
				continue
			}
			if err := f.check(f.Name); err != nil {
				return nil, err
			}
			output[f.Name] = max(0, f.Used)
		}
		if len(batch) < 100 || len(output) == len(grants) {
			break
		}
		offset += len(batch)
	}
	return output, nil
}
