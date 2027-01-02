package main

import (
	"maps"
	"net/http"
	"net/netip"
	"slices"
	"strings"
	"time"
)

// Each heartbeat authenticates the account and renews a short lease. The
// DPAPI-protected random device ID is never an access credential. Only its
// account-scoped digest is retained, and endpoints never go to disk.
const autoLease = 110 * time.Second

type autoRegistry struct {
	path    string
	policy  *autoPolicy
	devices map[string]*autoDevice
}

type autoDevice struct {
	id, user, network, address, fingerprint string
	roots                                   map[string]string
	until                                   time.Time
}

// A pair and all its pending tickets refer to these exact leases. Replacing
// either endpoint invalidates outstanding grants, even if its IP is reused.
type autoRoute struct {
	source, receiver *autoDevice
	roots            map[string]string
}

func (l *lanRegistry) expireAuto(now time.Time) {
	for id, d := range l.auto.devices {
		if !now.Before(d.until) {
			delete(l.auto.devices, id)
		}
	}
	for id, v := range l.pairs {
		if a := v.auto; a != nil && (!now.Before(v.until) || l.auto.devices[a.source.id] != a.source || l.auto.devices[a.receiver.id] != a.receiver) {
			delete(l.pairs, id)
		}
	}
}

func (l *lanRegistry) allowed(r *http.Request, pair lanPair, p string) bool {
	route := pair.auto
	if route == nil {
		return checkPolicy(pair.guest, p, 0, false) == 200 && checkPolicy(pair.host, p, 0, false) == 200
	}
	root, _, _ := strings.Cut(strings.TrimPrefix(p, "/"), "/")
	id := route.roots[root]
	if id == "" || route.receiver.network != clientIP(r) {
		return false
	}
	for _, user := range []string{pair.guest, pair.host} {
		info, err := rights(user)
		if err != nil || !slices.ContainsFunc(info.Folders, func(f folderInfo) bool { return autoRoot(f) && f.ID == id && f.Name == root }) {
			return false
		}
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	now := time.Now()
	for _, d := range []*autoDevice{route.source, route.receiver} {
		if l.auto.devices[d.id] != d || !now.Before(d.until) || l.auto.policy.Blocked[d.user] {
			return false
		}
	}
	return l.auto.policy.Enabled[id] && route.source.roots[root] == id
}

func autoRoot(f folderInfo) bool {
	return f.ID != "" && f.WorkspaceID == "" && f.Kind == ""
}

type autoPeer struct {
	Pair        string   `json:"pair"`
	Address     string   `json:"address"`
	Fingerprint string   `json:"fingerprint"`
	Folders     []string `json:"folders"`
}

type autoReply struct {
	Folders []string   `json:"folders"`
	Peers   []autoPeer `json:"peers"`
	Blocked bool       `json:"blocked"`
}

func autoEndpoint(d map[string]any, user, network string) (*autoDevice, error) {
	secret := field(d, "device")
	if !lanHex.MatchString(secret) || network == "" {
		return nil, bad
	}
	v := &autoDevice{id: deviceReference(user, secret), user: user, network: network, address: field(d, "address"), fingerprint: field(d, "fingerprint"), roots: map[string]string{}}
	if v.address == "" && v.fingerprint == "" {
		return v, nil
	}
	ap, err := netip.ParseAddrPort(v.address)
	if err != nil || !ap.Addr().Is4() || !ap.Addr().IsPrivate() || ap.Port() < 1024 || ap.String() != v.address || !lanHex.MatchString(v.fingerprint) {
		return nil, bad
	}
	roots, ok := d["folders"].([]any)
	if !ok || len(roots) > 32 {
		return nil, bad
	}
	for _, raw := range roots {
		name, ok := raw.(string)
		if !ok || name == "" || !validPath("/"+name, false) || strings.Contains(name, "/") {
			return nil, bad
		}
		v.roots[name] = ""
	}
	return v, nil
}

func (l *lanRegistry) announce(r *http.Request, c credentials, op string, d map[string]any) (any, error) {
	if limited("autoswarm:"+c.u, 120) {
		return nil, slow
	}
	var node *autoDevice
	var err error
	if op == "lan-auto" {
		node, err = autoEndpoint(d, c.u, clientIP(r))
		if err != nil {
			return nil, err
		}
	}
	account, err := rights(c.u)
	if err != nil {
		return nil, err
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	if err = l.auto.load(); err != nil {
		return nil, err
	}
	policy := l.auto.policy
	out := autoReply{Folders: []string{}, Peers: []autoPeer{}, Blocked: policy.Blocked[c.u]}
	disabled, _ := d["disabled"].(bool)
	if out.Blocked || disabled {
		if node != nil {
			delete(l.auto.devices, node.id)
			l.expireAuto(time.Now())
		}
		return out, nil
	}
	visible := make(map[string]string)
	for _, f := range account.Folders {
		if autoRoot(f) && policy.Enabled[f.ID] {
			out.Folders = append(out.Folders, f.Name)
			visible[f.Name] = f.ID
		}
	}
	if node == nil {
		return out, nil
	}
	for name := range node.roots {
		if id, ok := visible[name]; ok {
			node.roots[name] = id
		} else {
			delete(node.roots, name)
		}
	}
	now := time.Now()
	l.expireAuto(now)
	old := l.auto.devices[node.id]
	if old == nil && len(l.auto.devices) >= 512 {
		return nil, slow
	}
	if old == nil {
		count := 0
		for _, active := range l.auto.devices {
			if active.user == node.user {
				count++
			}
		}
		if count >= 32 {
			return nil, slow
		}
	}
	if old != nil && old.address == node.address && old.fingerprint == node.fingerprint && old.network == node.network && maps.Equal(old.roots, node.roots) {
		node = old
	} else {
		l.auto.devices[node.id] = node
	}
	node.until = now.Add(autoLease)
	l.expireAuto(now)
	out.Peers = l.autoPeers(node, visible, now)
	return out, nil
}

// Spread recipients over the available sources using a stable per-device
// ordering. Renewing a heartbeat must not churn in-flight pair IDs.
func (l *lanRegistry) autoPeers(receiver *autoDevice, visible map[string]string, now time.Time) []autoPeer {
	current := make(map[*autoDevice]string)
	for id, p := range l.pairs {
		if p.auto != nil && p.auto.receiver == receiver && now.Before(p.until) {
			current[p.auto.source] = id
		}
	}
	type choice struct {
		source *autoDevice
		roots  map[string]string
		rank   string
	}
	var choices []choice
	for _, source := range l.auto.devices {
		if source == receiver || source.network != receiver.network || len(source.roots) == 0 {
			continue
		}
		roots := map[string]string{}
		for name, id := range source.roots {
			if id != "" && visible[name] == id {
				roots[name] = id
			}
		}
		if len(roots) > 0 {
			choices = append(choices, choice{source, roots, deviceReference(receiver.id, source.id)})
		}
	}
	slices.SortFunc(choices, func(a, b choice) int {
		if (current[a.source] != "") != (current[b.source] != "") {
			if current[a.source] != "" {
				return -1
			}
			return 1
		}
		return strings.Compare(a.rank, b.rank)
	})
	peers := make([]autoPeer, 0, min(8, len(choices)))
	for _, item := range choices {
		if len(peers) == 8 {
			break
		}
		src := item.source
		key := current[src]
		if key == "" {
			if len(l.pairs) >= 4096 {
				continue
			}
			key = token()
		} else {
			delete(current, src)
		}
		route := &autoRoute{src, receiver, item.roots}
		l.pairs[key] = lanPair{host: src.user, guest: receiver.user, addr: src.address, fingerprint: src.fingerprint, until: receiver.until, auto: route}
		peers = append(peers, autoPeer{key, src.address, src.fingerprint, slices.Sorted(maps.Keys(item.roots))})
	}
	for _, key := range current {
		delete(l.pairs, key)
	}
	return peers
}
