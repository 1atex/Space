package main

import "slices"

// Workspace memberships are managed separately. Ordinary invitations and
// personal edits may never mint access to a workspace folder.
func (c *memberConfig) personalGrants(input any, empty bool) (memberGrants, error) {
	grants, err := c.parseGrants(input, empty)
	if err != nil {
		return nil, err
	}
	for key := range grants {
		if id, _ := workspaceField(key); id != "" {
			return nil, memberBadGrants
		}
	}
	return grants, nil
}

type memberPlan struct {
	user                         *memberUser
	groups                       groupList
	direct, inherited, effective memberGrants
}

// The preview and the write path use the same plan under the membership
// lock. Saving always recalculates it and checks the group revision again.
func (s *memberStore) planMember(name string, input any, disable bool, rev string) (*memberPlan, error) {
	if !memberName.MatchString(name) {
		return nil, memberBadName
	}
	if name == s.config.Owner {
		return nil, memberOwnerProtected
	}
	if s.config.users[name] == nil {
		return nil, memberMissing
	}
	direct, err := s.config.personalGrants(input, true)
	if err != nil {
		return nil, err
	}
	if disable && len(direct) > 0 {
		return nil, memberBadGrants
	}
	if err = s.authenticate(); err != nil {
		return nil, err
	}
	u, err := s.admin.user(name)
	if err != nil {
		return nil, err
	}
	if !u.managed(name, "") || u.ID <= 0 {
		return nil, memberMissing
	}
	gs, err := s.groups()
	if err != nil {
		return nil, err
	}
	inherited, _, revision := gs.inherited(name)
	if disable {
		inherited = memberGrants{}
	} else {
		if rev != revision {
			return nil, groupConflict
		}
		if _, err = s.individual(name, u.ID, inherited); err != nil {
			return nil, err
		}
		for key, role := range s.config.users[name] {
			if id, _ := workspaceField(key); id != "" {
				direct[key] = role
			}
		}
	}
	return &memberPlan{user: u, groups: gs, direct: direct, inherited: inherited, effective: combine(direct, inherited)}, nil
}

func (s *memberStore) previewMemberChange(d map[string]any) (map[string]any, error) {
	if d["workspaceId"] != nil || d["disable"] != nil {
		return nil, memberBadGrants
	}
	if _, edit := d["username"]; !edit {
		g, err := s.config.personalGrants(d["grants"], false)
		if err != nil {
			return nil, err
		}
		return map[string]any{"folders": s.config.visibleFolders(g)}, nil
	}
	name := field(d, "username")
	plan, err := s.planMember(name, d["grants"], false, field(d, "groupRev"))
	if err != nil {
		return nil, err
	}
	before, err := s.config.live(name, plan.user)
	if err != nil {
		return nil, err
	}
	return map[string]any{"folders": plan.visible(s.config, name), "before": before}, nil
}

func (plan *memberPlan) visible(c *memberConfig, name string) []map[string]any {
	via := map[string][]string{}
	for _, group := range plan.groups {
		if _, ok := slices.BinarySearch(group.Members, name); ok {
			for id := range group.Grants {
				via[id] = append(via[id], group.Name)
			}
		}
	}
	folders := c.visibleFolders(plan.effective)
	for _, f := range folders {
		id := field(f, "id")
		f["direct"] = plan.direct[id]
		f["groups"] = append([]string{}, via[id]...)
		if plan.inherited[id] != "" {
			f["inherited"] = plan.inherited[id]
		}
	}
	return folders
}
