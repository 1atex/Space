package main

import "testing"

func TestPublishBoundary(t *testing.T) {
	a := accountInfo{Owner: true, Folders: []folderInfo{
		{Name: "Проект · Входящие", WorkspaceID: "a", Kind: "inbox", Role: "write"},
		{Name: "Проект · anya", WorkspaceID: "a", Kind: "personal", Role: "write"},
		{Name: "Проект · Готовое", WorkspaceID: "a", Kind: "ready", Role: "write"},
		{Name: "Другое · Готовое", WorkspaceID: "b", Kind: "ready", Role: "write"},
		{Name: "Личное", Role: "write"},
	}}
	src, dst := "/Проект · anya/снимки/дача.png", "/Проект · Готовое/дача.png"
	if !readyPair(a, src, dst) || !readyPair(a, "/Проект · Входящие/test.jpg", dst) {
		t.Fatal("valid selection rejected")
	}
	for _, p := range [][2]string{{"/Личное/test", dst}, {src, "/Другое · Готовое/дача.png"}, {src, dst + "/sub"}, {src, "/Проект · Готовое/CON.zip"}, {dst, src}, {"/Проект · anya/.space-abc.part", dst}, {src, "/Проект · Готовое/../file"}} {
		if readyPair(a, p[0], p[1]) {
			t.Fatal(p)
		}
	}
	a.Owner = false
	if readyPair(a, src, dst) {
		t.Fatal("member must not publish")
	}
}
