package main

import (
	"net/http"
	"strings"
)

func english(r *http.Request) bool {
	return strings.EqualFold(r.Header.Get("X-Space-Language"), "en")
}

var englishMessages = map[string]string{
	"В Veldisk Delivery недостаточно места.": "Not enough room in Veldisk Delivery.", "Отправка недоступна или срок её действия истёк.": "This delivery is unavailable or has expired.",
	string(teamInvalid):               "Check the CSV or version 1 JSON format, folder names, roles and quotas.",
	string(teamMapping):               "Match each person to a different active account or skip them.",
	string(teamStale):                 "Team membership or permissions changed. Review the transfer again.",
	string(rootBusy):                  "This folder is busy. Wait for the transfer to finish and try again.",
	string(rootLast):                  "Keep at least one accessible folder.",
	string(rootReserved):              "This name is reserved to protect older transfers. Choose another name.",
	string(rootConfirm):               "Check the folder name and refresh the list.",
	string(rootSmall):                 "This limit is below the space already in use.",
	string(rootTemplateLimit):         "Templates support up to 256 subfolders and 16 levels.",
	string(rootTemplatePartial):       "The folder was created, but its structure was only partially applied. Refresh the list.",
	"Space Drop · Файл готов":         "Space Drop · File ready",
	"Space Drop · Файл передан":       "Space Drop · File delivered",
	"Space Drop отключён на сервере.": "Space Drop is disabled on this server.",
	"Архив повреждён. Восстановление остановлено.":                                                "The archive is damaged. Restore stopped.",
	"В Space Drop недостаточно места. Закройте старые ссылки или обратитесь к владельцу сервера.": "Space Drop is out of space. Close old links or contact the server owner.",
	"В папке недостаточно места.":                                                                 "This folder is out of space. Free up space or ask the owner to increase its quota.",
	"Вам открыт доступ":                                                                  "You have been granted access",
	"Введите код из приложения или резервный код.":                                       "Enter a code from your authenticator app or a recovery code.",
	"Введите название приглашения длиной до 100 символов.":                               "Enter an invitation name up to 100 characters long.",
	"Введите уникальное имя пространства до 60 символов без символов Windows и знака ·.": "Choose a unique workspace name up to 60 characters. Avoid · and characters reserved by Windows.",
	"Включена двухфакторная защита. Подключите ПК через браузер.":                        "Two-factor authentication is on. Connect this PC through the browser.",
	"Войдите заново.":          "Sign in again.",
	"Выберите отдельный файл.": "Select a single file.",
	"Выберите свободное имя папки до 60 символов без знака · и запрещённых символов Windows.": "Choose an available folder name up to 60 characters. Avoid · and characters reserved by Windows.",
	"Выберите существующие папки и укажите права чтения или записи.":                          "Select existing folders and assign read or write access.",
	"Выберите файл для отправки ссылки.":                                                      "Select a file to share by link.",
	"Группа с этим названием уже существует.":                                                 "A group with this name already exists.",
	"Доступ к диску закрыт.":                                                                  "Drive access has been revoked.",
	"Доступ к пространству закрыт. Попросите владельца подключить вас снова.":                 "Workspace access has been revoked. Ask the owner to invite you again.",
	"Доступ уже менялся. Попросите новое приглашение.":                                        "Access has changed. Request a new invitation.",
	"Заканчивается место":                                                                     "Low storage space",
	"Закройте неиспользуемые ссылки.":                                                         "Close unused links.",
	"История временно недоступна.":                                                            "History is temporarily unavailable.",
	"История изменений недоступна.":                                                           "Change history is unavailable.",
	"Каждая квота должна быть от 1 до 10 240 ГиБ.":                                            "Each quota must be between 1 and 10,240 GiB.",
	"Код не подошёл или уже использован. Попробуйте новый код.":                               "Incorrect or previously used code. Try a new code.",
	"Количество участников от 1 до 1000.":                                                     "Choose between 1 and 1,000 members.",
	"Логин должен начинаться с буквы или цифры. Используйте 1–63 символа a–z, 0–9, _ или -.":  "Start the username with a letter or digit. Use 1–63 characters from a–z, 0–9, _ and -.",
	"Настройки групп изменились. Обновите список участников и повторите.":                     "Group settings changed. Refresh the member list and try again.",
	"Настройки папок и доступа не совпадают. Обратитесь к владельцу диска.":                   "Folder and access settings do not match. Contact the drive owner.",
	"Начните настройку заново. Срок подтверждения истёк.":                                     "Confirmation expired. Restart setup.",
	"Не найдено.":              "Not found.",
	"Не удалось передать файл": "File transfer failed",
	"Не удалось связаться с хранилищем. Попробуйте позже.":                                                "Could not reach storage. Try again later.",
	"Не удалось создать аккаунт. Проверьте логин и пароль.":                                               "Could not create the account. Check the username and password.",
	"Не удалось сохранить файл. Повторите отправку позже.":                                                "Could not save the file. Try uploading again later.",
	"Не удалось сохранить файл. Свяжитесь с организатором.":                                               "Could not save the file. Contact the organizer.",
	"Не хватает места для сохранения версии. Попросите владельца освободить место в корзине или истории.": "Not enough space to keep a version. Ask the owner to free up space in Trash or History.",
	"Не хватает места для этого файла. Свяжитесь с организатором.":                                        "Not enough space for this file. Contact the organizer.",
	"Недопустимый диапазон файла.":                                                                        "Invalid file range.",
	"Неизвестное действие.":                                                                               "Unknown action.",
	"Нет доступа к этой операции.":                                                                        "You do not have permission to do this.",
	"Нет ответа от хранилища. Повторите позже.":                                                           "Storage did not respond. Try again later.",
	"Операция недоступна или это имя уже занято.":                                                         "This action is unavailable or the name is taken.",
	"Отключите старые устройства.":                                                                        "Disconnect old devices.",
	"Откройте «Передачи» на этом ПК.":                                                                     "Open Transfers on this PC.",
	"Папка не найдена или имя уже занято.":                                                                "Folder not found or name already taken.",
	"Пароль должен содержать 12–128 символов, без пробелов по краям и без $ или { в начале.":              "Use 12–128 characters. Avoid leading or trailing spaces and do not start with $ or {.",
	"Пароль не подошёл.":                                                                                  "Incorrect password.",
	"Переименуйте файл и повторите отправку.":                                                             "Rename the file and upload it again.",
	"Проверьте имя отправителя.":                                                                          "Check the sender name.",
	"Подключение истекло. Начните заново на ПК.":                                                          "Connection expired. Start again on your PC.",
	"Позиция загрузки изменилась. Обновите состояние файла.":                                              "Upload position changed. Refresh the file status.",
	"Поиск устарел. Запустите его ещё раз.":                                                               "Search expired. Run the search again.",
	"Попросите организатора проверить получение файла.":                                                   "Ask the organizer to check file delivery.",
	"Права владельца менять нельзя.":                                                                      "Owner permissions cannot be changed.",
	"Права изменились вне Space. Сверьте права участника с настройками групп.":                            "Permissions changed outside Space. Check this member’s access against group settings.",
	"Приглашение недействительно, истекло или уже использовано.":                                          "This invitation is invalid, expired or already used.",
	"Приём файлов закрыт. Попросите новую ссылку.":                                                        "File collection is closed. Request a new link.",
	"Проверьте введённые данные.":                                                                         "Check your input.",
	"Проверьте доступный лимит для общих папок.":                                                          "Check the available quota for shared folders.",
	"Проверьте имя и параметры.":                                                                          "Check the name and settings.",
	"Проверьте логин и пароль.":                                                                           "Check your username and password.",
	"Проверьте название, список участников и доступ. В группе может быть до 200 участников и 64 папок.":   "Check the group name, membership and permissions. Groups support up to 200 members and 64 folders.",
	"Проверьте пароль от аккаунта.":                                                                       "Check your account password.",
	"Проверьте размер файла и повторите отправку.":                                                        "Check the file size and try uploading again.",
	"Проверьте шесть цифр в окне Space на вашем ПК.":                                                      "Check the six digits in the Space window on your PC.",
	"Пространство не найдено.":                                                                            "Workspace not found.",
	"Размер файла превышает ограничение.":                                                                 "File exceeds the size limit.",
	"Сервис ссылок временно недоступен.":                                                                  "The link service is temporarily unavailable.",
	"Слишком много запросов. Повторите позже.":                                                            "Too many requests. Try again later.",
	"Слишком много объектов для одной версии. Разделите операцию на части.":                               "Too many items for one version. Split the operation into smaller batches.",
	"Сначала закройте старые ссылки.":                                                                     "Close old links first.",
	"Срок от 1 до 30 дней.":                                                                               "Select a duration of 1–30 days.",
	"Срок ссылки истёк, доступ закрыт или файл изменился.":                                                "This link expired, access was revoked or the file changed.",
	"Ссылка закрыта или срок её действия истёк.":                                                          "This link is closed or expired.",
	"Такое имя уже существует.":                                                                           "That name is already in use.",
	"Укажите срок от 1 до 30 дней и лимит в пределах квоты входящих.":                                     "Select a duration of 1–30 days and a limit within the inbox quota.",
	"Управлять папкой может только её создатель или владелец диска.":                                      "Only the folder creator or drive owner can manage this folder.",
	"Устройство уже отключено или не найдено.":                                                            "This device was already disconnected or could not be found.",
	"Участник не найден.":                                                                                 "Member not found.",
	"Участник получает доступ через группу. Настроить права можно в разделе «Участники» у владельца диска.": "This member has group access. The drive owner can change permissions in Members.",
	"Файл ещё загружается.":                                          "This file is still uploading.",
	"Файл занят.":                                                    "This file is busy.",
	"Файл изменился после открытия.":                                 "The file changed since you opened it.",
	"Файл скачан по ссылке":                                          "File downloaded via link",
	"Файл, папка или ссылка не найдены.":                             "File, folder or link not found.",
	"Хранилище не выполнило операцию.":                               "Storage could not complete the operation.",
	"Центр уведомлений недоступен.":                                  "Notifications are unavailable.",
	"Эта версия уже восстановлена, удалена или срок хранения истёк.": "This version was already restored, deleted or expired.",
	"Этот логин недоступен. Выберите другой.":                        "That username is unavailable. Choose another.",
}

func messageEN(s string) string {
	if text, ok := englishMessages[s]; ok {
		return text
	}
	return s
}

// Translate only application-owned fields. Names, links and paths are user data.
func translateNotice(n *noticeRow) {
	switch n.Kind {
	case fileDirect, fileFeed:
		user := n.Actor
		if user == "Гость" {
			user = "Guest"
		}
		n.Title = user + " uploaded a file"
		if n.Kind == fileDirect {
			n.Title += " for you"
		}
	case 1:
		user, verb, ok := strings.Cut(n.Title, " ")
		if !ok {
			return
		}
		if user == "Гость" {
			user = "Guest"
		}
		action := map[string]string{"добавил файл": "added a file", "создал папку": "created a folder",
			"обновил файл": "updated a file", "удалил": "deleted an item", "переместил": "moved an item",
			"скопировал": "copied an item", "восстановил": "restored an item"}
		if translation := action[verb]; translation != "" {
			n.Title = user + " " + translation
		}
	case 2:
		n.Title = messageEN(n.Title)
		for prefix, en := range map[string]string{"Доступ получил ": "Access granted to ", "Изменены права · ": "Permissions changed · ", "Доступ закрыт · ": "Access revoked · "} {
			if name, ok := strings.CutPrefix(n.Title, prefix); ok {
				n.Title = en + name
				break
			}
		}
		if !strings.HasPrefix(n.Title, "Access revoked · ") {
			if s, ok := strings.CutSuffix(n.Detail, " · Чтение"); ok {
				n.Detail = s + " · Read"
			}
			if s, ok := strings.CutSuffix(n.Detail, " · Редактирование"); ok {
				n.Detail = s + " · Edit"
			}
		}
	case 4:
		n.Title, n.Detail = messageEN(n.Title), messageEN(n.Detail)
	case 8:
		n.Title = messageEN(n.Title)
	case 16:
		n.Title = messageEN(n.Title)
		if folder, ok := strings.CutSuffix(n.Detail, " · занято 90% или больше"); ok {
			n.Detail = folder + " · 90% or more used"
		}
	case 32:
		if user, ok := strings.CutPrefix(n.Title, "Папка готова · "); ok {
			n.Title = "Folder ready · " + user
		}
	}
}
