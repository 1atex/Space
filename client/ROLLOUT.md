# Windows update waves

Use this only on a server that publishes its own signed Space.exe and update.json. The official build always asks its embedded publisher for updates. A storage administrator cannot set a replacement key or URL.

## Publisher procedure

1. Test the build on a separate channel. Save the previous signed release. Publish rollout.json beside update.json before replacing the executable and switching the manifest. Use an atomic rename for each file.
2. Start with the first group. For example, for a future 0.22.0 release use the following file.

~~~json
{"version":"0.22.0","percent":0,"paused":false,"stopOnRollback":true}
~~~

3. Ask volunteers to enable **Receive updates in the first group** in the tray. Check that the new build launches, mounts the drive and completes a test transfer. Then raise percent to 25 and finally 100. Promotion is an explicit publisher decision. Percentages select stable local buckets, so a small team may see a different proportion.
4. Set paused to true to halt new offers. When stopOnRollback is true, the publisher can also pause automatically after an authenticated drive on that same host reports a rejected build and a successful remount on the older version. The marker is `secrets/rollout-<sha256>.paused` relative to the portal policy directory. Investigate before resuming. Publish a corrected higher version for clients that rejected a build.

A malformed file or a different version pauses offers. Without rollout.json the offer is open to everyone. Remove the file after the release completes. Before 0.21, clients cannot interpret a hold and receive a temporary HTTP 503 while a wave is restricted. Publish 0.21.0 to everyone before staging later versions.

The update endpoint receives only the volunteer flag or a number from 0 to 99 for wave selection. A cohort is not an access control. Direct downloads and previously staged updates remain available. Automatic pause uses advisory client reports. Offline devices and clients on unrelated storage hosts cannot report rollback to the publisher. A missing report does not imply success.

# Поэтапное обновление Windows

Эти настройки применяются у издателя подписанных Space.exe и update.json. На обычном сервере хранения менять ничего не нужно. Ключ и адрес издателя встроены в клиент.

1. До публикации новой версии положите rollout.json из примера рядом с update.json. Укажите точную версию. Заменяйте файлы атомарно. Установщик публикуется перед манифестом.
2. При percent 0 обновление получит первая группа. Её участники включают «Получать обновления в первой группе» в меню у часов.
3. Проверьте запуск, подключение диска и передачу файла. Издатель меняет percent сначала на 25, затем на 100. Распределение по группам устойчивое, доля на маленькой выборке может отличаться.
4. Для остановки установите paused в true. При stopOnRollback сервер приостанавливает следующие выдачи, если подключённый к самому издателю клиент после отката сообщил об отклонённой версии и повторном подключении диска. Маркер хранится в `secrets/rollout-<sha256>.paused`. Для отклонивших сборку ПК потребуется исправленная версия с большим номером.

Неверная версия или ошибка в файле останавливает выдачу. Без rollout.json выпуск доступен всем. Старые клиенты во время ограниченной волны получают временный ответ HTTP 503. Переход на 0.21.0 проводится сразу для всех.

При проверке обновления клиент сообщает только признак первой группы или номер от 0 до 99. Ограничение касается новых предложений автообновления. Прямые загрузки и уже скачанные обновления остаются доступны. Отчёт об откате поступает от авторизованного клиента и носит диагностический характер. ПК без связи и клиенты стороннего сервера не сообщают об откате издателю.
