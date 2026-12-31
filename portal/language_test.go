package main

import (
	"net/http/httptest"
	"strings"
	"testing"
)

func TestClientLanguage(t *testing.T) {
	for _, test := range []struct{ lang, want string }{{"en", "permission"}, {"ru", "Нет доступа"}, {"", "Нет доступа"}} {
		r := httptest.NewRequest("GET", apiPrefix+"notifications", nil)
		r.Header.Set("X-Space-Language", test.lang)
		w := httptest.NewRecorder()
		fail(w, r, denied)
		if w.Code != 403 || !strings.Contains(w.Body.String(), test.want) {
			t.Fatalf("%s: %s", test.lang, w.Body.String())
		}
	}
	for _, test := range []struct {
		kind                      int
		title, detail, want, body string
	}{
		{1, "alex добавил файл", "", "alex added a file", ""},
		{2, "Доступ получил alex", "Фото · Чтение", "Access granted to alex", "Фото · Read"},
		{2, "Доступ закрыт · alex", "Фото · Чтение", "Access revoked · alex", "Фото · Чтение"},
		{4, "Не удалось передать файл", "Откройте «Передачи» на этом ПК.", "File transfer failed", "Open Transfers on this PC."},
		{8, "Space Drop · Файл готов", "Войдите заново.", "Space Drop · File ready", "Войдите заново."},
		{16, "Заканчивается место", "Проект · занято 90% или больше", "Low storage space", "Проект · 90% or more used"},
		{32, "Папка готова · alex", "Кино · 5", "Folder ready · alex", "Кино · 5"},
	} {
		n := noticeRow{Kind: test.kind, Title: test.title, Detail: test.detail, Path: "/Проект/Чтение"}
		translateNotice(&n)
		if n.Title != test.want || n.Detail != test.body || n.Path != "/Проект/Чтение" {
			t.Fatalf("unexpected translation %+v", n)
		}
	}
}
