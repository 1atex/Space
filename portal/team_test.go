package main

import (
	"encoding/json"
	"maps"
	"reflect"
	"strings"
	"testing"
)

func TestTeamDocuments(t *testing.T) {
	doc := teamDocument{
		Version: 1,
		Folders: []teamFolder{{"Проект, январь", 10}, {"=Test", 11}, {"'+X", 7}},
		Members: []teamMember{{"alex", memberGrants{"Проект, январь": "read", "=Test": "write"}}, {"art", memberGrants{}}},
		Groups:  []teamGroup{{"@edit", []string{"alex", "art"}, memberGrants{"'+X": "write"}}},
	}
	text := doc.csv()
	if !strings.Contains(text, "'@edit") || !strings.Contains(text, "'=Test") || !strings.Contains(text, "''+X") {
		t.Fatal("unsafe CSV cell", text)
	}
	csv, e := teamRead("csv", text)
	if e != nil || !reflect.DeepEqual(csv, doc) {
		t.Fatal(e, csv)
	}
	raw, _ := json.Marshal(doc)
	v, e := teamRead("json", string(raw))
	if e != nil || !reflect.DeepEqual(v, doc) {
		t.Fatal(e, v)
	}
	for _, bad := range []string{"", "{}", "[]", string(raw) + "{}",
		strings.Replace(string(raw), "version", "other", 1),
		strings.Replace(string(raw), `"version":1`, `"VERSION":1,"version":1`, 1),
		strings.Replace(string(raw), `"grants":`, `"grants":{},"grants":`, 1), strings.Replace(string(raw), "read", "admin", 1),
		strings.Replace(string(raw), "alex", "../guest", 1), strings.Replace(string(raw), "@edit", "/", 1),
		strings.Replace(string(raw), "=Test", " Проект ", 1), strings.Replace(string(raw), "10", "0", 1)} {
		if _, e = teamRead("json", bad); e == nil {
			t.Error("accepted invalid JSON", bad)
		}
	}
	for _, bad := range []string{"", "wrong header", text + "a,b", text + "alex,,other,,\n", text + "art,,=Test,admin,\n", text + "alex,,=Test,read,\n", text + "alex,,=Test,write,999\n"} {
		if _, e = teamRead("csv", bad); e == nil {
			t.Error("accepted invalid CSV", bad)
		}
	}
}

const teamCSV = "username,group,folder,role,quotaGiB\n" +
	"newname,,Общая,read,2\nnewname,,Участник 2,read,30\n" +
	"newname,Editors,Проект,write,20\n" +
	"missing,Editors,Проект,write,20\n"

func teamPreview(t *testing.T, in teamInput) *teamPlan {
	t.Helper()
	v, e := teamAction("owner", "team-preview", in)
	if e != nil {
		t.Fatal(e)
	}
	return v["plan"].(*teamPlan)
}
func TestTeamTransfer(t *testing.T) {
	m := wsFixture(t)
	in := teamInput{Format: "csv", Text: teamCSV, Mapping: map[string]string{"newname": "user1", "missing": ""}}
	for _, op := range []string{"team-export", "team-inspect", "team-preview", "team-apply"} {
		if _, e := teamAction("user1", op, in); e != memberDenied {
			t.Fatal("non-owner approved", op, e)
		}
	}
	for _, target := range []string{"user1", "owner", "nobody"} {
		in.Mapping["missing"] = target
		if _, e := teamAction("owner", "team-preview", in); e != teamMapping {
			t.Fatal(target, e)
		}
	}
	in.Mapping["missing"] = ""
	plan := teamPreview(t, in)
	if len(plan.Folders) != 1 || plan.Folders[0].Name != "Проект" || len(plan.Groups) != 1 || len(plan.Groups[0].Members) != 1 || plan.Groups[0].Members[0] != "user1" || len(plan.Skipped) != 1 || plan.KeptRoles[0].Grants["Общая"] != "write" {
		t.Fatalf("bad preview %+v", plan)
	}
	if len(readACL(t, "owner")) != 3 || len(readACL(t, "user1")) != 2 {
		t.Fatal("preview mutated storage")
	}
	if _, e := teamAction("owner", "team-apply", in); e != teamStale {
		t.Fatal("missing confirmation", e)
	}
	in.Revision = plan.Revision
	in.Mapping["newname"] = "user2"
	if _, e := teamAction("owner", "team-apply", in); e != teamStale {
		t.Fatal("modified identity", e)
	}
	in.Mapping["newname"] = "user1"
	if _, e := teamAction("owner", "team-apply", in); e != nil {
		t.Fatal(e)
	}
	cfg, e := memberReadConfig()
	if e != nil {
		t.Fatal(e)
	}
	root := cfg.Spaces[3].ID
	if cfg.Spaces[0].GiB != 80 || cfg.Spaces[3].Name != "Проект" || cfg.users["user1"][root] != "write" || cfg.users["user1"]["second"] != "read" || cfg.users["user1"]["common"] != "write" || cfg.users["user2"][root] != "" || m.users["missing"] != nil {
		t.Fatal("wrong ACL", cfg)
	}
	if _, e := teamAction("owner", "team-apply", in); e != teamStale {
		t.Fatal("replayed preview", e)
	}
	p := teamPreview(t, in)
	if len(p.Folders)+len(p.Groups)+len(p.Members) != 0 || len(p.KeptGroups) != 1 {
		t.Fatal("repeated import", p)
	}
	for _, format := range []string{"csv", "json"} {
		v, e := teamAction("owner", "team-export", teamInput{Format: format})
		if e != nil {
			t.Fatal(e)
		}
		text := v["text"].(string)
		for _, s := range []string{"owner", "password", "secret", "missing", "token", "admin", "redacted", root} {
			if strings.Contains(text, s) {
				t.Fatal("unexpected data", s)
			}
		}
		doc, e := teamRead(format, text)
		if e != nil || len(doc.Groups) != 1 || doc.Groups[0].Grants["Проект"] != "write" || len(doc.Members) != 2 || doc.Members[0].Grants["Проект"] != "" || doc.Members[0].Grants["Участник 2"] != "read" {
			t.Fatal("direct and inherited grants mixed", doc, e)
		}
	}
}

func TestTeamRecovery(t *testing.T) {
	for _, fail := range []string{"before-folder", "put"} {
		t.Run(fail, func(t *testing.T) {
			m := wsFixture(t)
			in := teamInput{Format: "csv", Text: teamCSV, Mapping: map[string]string{"newname": "user1", "missing": ""}}
			if fail == "put" {
				sharedDo(t, "owner", "-create", sharedData{"name": "Проект", "gib": 20})
			}
			in.Revision = teamPreview(t, in).Revision
			m.fail = fail
			if _, e := teamAction("owner", "team-apply", in); e == nil {
				t.Fatal("expected interrupted operation")
			}
			m.fail = ""
			plan := teamPreview(t, in)
			if len(plan.Folders) != 0 {
				t.Fatal("root not recovered")
			}
			if fail == "put" && len(plan.Members)+len(plan.Groups) != 0 {
				t.Fatal("ACL not reconciled")
			}
			in.Revision = plan.Revision
			if _, e := teamAction("owner", "team-apply", in); e != nil {
				t.Fatal(e)
			}
			cfg, e := memberReadConfig()
			if e != nil || len(cfg.Spaces) != 4 || !maps.Equal(cfg.users["user1"], memberGrants{"first": "write", "common": "write", "second": "read", cfg.Spaces[3].ID: "write"}) {
				t.Fatal(e, cfg)
			}
		})
	}
}

func TestTeamReservedAndChangedIdentity(t *testing.T) {
	m := rootFixture(t)
	in := teamInput{Format: "csv", Text: teamCSV, Mapping: map[string]string{"newname": "user1", "missing": ""}}
	in.Revision = teamPreview(t, in).Revision
	m.users["user1"]["id"] = 940
	if _, e := teamAction("owner", "team-apply", in); e != teamStale {
		t.Fatal("recycled account accepted", e)
	}
	sharedDo(t, "owner", "-archive", sharedData{"folderId": "second", "name": "Участник 2"})
	if _, e := teamAction("owner", "team-preview", in); e != rootReserved {
		t.Fatal("reserved root reused", e)
	}
}
