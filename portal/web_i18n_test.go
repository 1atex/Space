package main

import (
	"encoding/json"
	"io/fs"
	"regexp"
	"strings"
	"testing"
)

func TestWebTranslations(t *testing.T) {
	read := func(name string) string {
		b, err := assets.ReadFile(name)
		if err != nil {
			t.Fatal(err)
		}
		return string(b)
	}
	_, data, ok := strings.Cut(read("static/i18n.js"), "const translations=")
	if !ok {
		t.Fatal("missing web dictionary")
	}
	var catalog map[string]string
	if err := json.NewDecoder(strings.NewReader(data)).Decode(&catalog); err != nil {
		t.Fatal(err)
	}
	cyrillic := regexp.MustCompile(`\p{Cyrillic}`)
	for key, value := range catalog {
		if strings.TrimSpace(value) == "" || cyrillic.MatchString(value) || strings.ContainsAny(value, "<>\"") {
			t.Errorf("%q needs an English plain-text translation", key)
		}
	}
	check := func(file, key string) {
		if _, ok := catalog[key]; !ok {
			t.Errorf("%s missing translation for %q", file, key)
		}
	}
	calls := regexp.MustCompile(`\btr\('([^']+)'\)`)
	markup := regexp.MustCompile(`[^<>"\n]*\p{Cyrillic}[^<>"\n]*`)
	names, err := fs.Glob(assets, "static/*")
	if err != nil {
		t.Fatal(err)
	}
	for _, name := range names {
		switch {
		case name == "static/landing.html":
			// The public page also runs as a standalone bundle without the portal dictionary.
			doc := read(name)
			paired := regexp.MustCompile(`data-(?:en|label)="[^"<>]+"[^>]*>[^<]*`)
			for _, block := range paired.FindAllString(doc, -1) {
				_, translation, _ := strings.Cut(block, `="`)
				value, _, _ := strings.Cut(translation, `"`)
				if cyrillic.MatchString(value) || strings.TrimSpace(value) == "" {
					t.Errorf("invalid English landing text %q", value)
				}
			}
			if left := markup.FindAllString(paired.ReplaceAllString(doc, ""), -1); len(left) != 0 {
				t.Errorf("missing landing translations: %q", left)
			}
		case strings.HasSuffix(name, ".html"):
			doc := read(name)
			_, scripts, ok := strings.Cut(doc, "<script")
			if !ok || !strings.HasPrefix(scripts, ` defer src="/space/i18n.js">`) {
				t.Errorf("%s must load translations before its UI scripts", name)
			}
			for _, key := range markup.FindAllString(doc, -1) {
				check(name, strings.TrimSpace(key))
			}
		case strings.HasSuffix(name, ".js") && name != "static/i18n.js":
			script := read(name)
			for _, m := range calls.FindAllStringSubmatch(script, -1) {
				check(name, m[1])
			}
			if cyrillic.MatchString(calls.ReplaceAllString(script, "")) {
				t.Errorf("%s contains untranslated text", name)
			}
		}
	}
}
