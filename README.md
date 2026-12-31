<p align="center">
  <picture>
    <source media="(max-width: 600px)" srcset="assets/readme/compact.svg">
    <img src="assets/readme/drive.svg" width="100%" alt="Space — a shared drive on your own server">
  </picture>
</p>

<p align="center">
  <strong>English</strong> · <a href="README.ru.md">Русский</a> &nbsp; · &nbsp; Windows 10/11 x64 &nbsp; · &nbsp; v0.13.0 &nbsp; · &nbsp; <a href="LICENSE">MIT</a>
</p>

<p align="center">
  <strong>Space</strong> puts a shared drive next to C: in File Explorer.<br>Invite a group with one link. Everyone gets their own login and sees only the folders they can access.
</p>

<p align="center">
  <a href="#windows">Connect a PC</a> &nbsp; · &nbsp;
  <a href="#team">Share a folder</a> &nbsp; · &nbsp;
  <a href="#drop">Space Drop</a> &nbsp; · &nbsp;
  <a href="#transfers">Transfers</a> &nbsp; · &nbsp;
  <a href="#server">Self-host</a> &nbsp; · &nbsp;
  <a href="#build">Build</a> &nbsp; · &nbsp;
  <a href="#tests">Benchmarks</a>
</p>

<p align="center">
  <picture>
    <source media="(max-width: 600px)" srcset="assets/readme/mobile.png">
    <img src="assets/readme/web.png" width="100%" alt="Space finds a folder and three files across two shared locations">
  </picture>
</p>

<sub>Search in the web app with sample data. The current Windows and web interfaces are in Russian.</sub>

## Eco mode in 0.13.0

After a minute without drive or window activity, Space releases read buffers, thumbnails and in-memory directory indexes. The drive stays mounted. Open a folder or file from Explorer or any other app to resume. Checking volume properties alone leaves the drive idle.

Transfers and client updates postpone idle mode. The client still receives file and permission changes. With a 0.13 server it skips intermediate progress reports for other people's uploads. After clearing its caches, Space asks Windows once to trim its working set. The first access may take a little longer. Memory usage depends on the workload and has no hard cap.

Eco mode is on by default. For faster first access, right-click the Space tray icon and clear **Экономичный режим**. The setting persists on this PC. Offline files and the upload queue stay on disk.

## Updates and access

The server owner can open **Участники** to check which installations are up to date. **Есть обновление** filters by available version. **Требуют внимания** shows failed updates and outdated installations that require a manual update. A person with multiple PCs appears once, with the most urgent issue first. Counts refer to installations per account seen in the last 30 days.

Starting with 0.12, the client reports a short status code alongside its version. This field contains no paths, PC names or error messages. The portal hides the status after ten minutes without a report. Older clients still show their version and last contact.

| Task | Where to go |
| --- | --- |
| Give the team access | In **Участники → Группы → Создать группу**, select people, folders and roles. A group can include up to 200 people and 64 folders. Workspace folders have separate membership. |
| Remove access | Remove the person from the group and check their individual permissions and other groups. The highest granted role applies. |
| Disconnect a PC | Open **Участники → Устройства** to revoke a browser-paired device. This stops new requests from that device. Local copies remain on the PC. |
| Check server health | Open **Участники → Сервер**. Every five seconds the view refreshes free space on the spool disk, folder quotas, transfers, portal memory and CPU, requests and HTTP 5xx errors. File storage may use another disk. |

### Protect your account

Open **Двухфакторная защита** in the account menu. Confirm your password, scan the QR code with a TOTP authenticator and enter the six digits. Keep the eight single-use recovery codes somewhere safe, separate from your phone. After signing in with a recovery code, you have five minutes to issue fresh codes or disable two-factor authentication by confirming your password.

Previously approved devices keep their access. If you connected using a password, pair the PC in the browser. Password-only WebDAV stops working for protected accounts.

### Switch servers

Right-click the tray icon and choose **Серверы и аккаунты → Добавить сервер или аккаунт**. Enter a domain, an address with a port or an HTTPS Space link. Accept the invitation in the browser first. The client takes only the server address from the link.

<p align="center"><img src="assets/readme/profiles.png" width="360" alt="Switching Space profiles"></p>

Space stores up to 16 encrypted profiles on Windows. One drive is active at a time. Each profile has its own cache and queue. Close open files and wait for transfers to finish before switching. Automatic updates require the built-in publisher domain and a valid signature. Update manually when using other servers.

### Back up the server

For the standard Linux Docker Compose installation, run `sudo python3 backup.py save /mnt/backup/space.tar` in `selfhost`. Services stop during the copy and restart before the archive check. Store this archive on protected media. It contains files, passwords and authentication keys. [Verify and restore onto a clean server](selfhost/README.md#backup).

<a id="windows"></a>

## Connect a Windows PC

1. Open the invitation from your host. Sign up or choose **У меня уже есть аккаунт** to add the folder to an existing account.
2. Download **Space.exe** from that host's `/space/` page. Everyone on the same server uses the same build. Windows may ask to install the bundled WinFsp driver on first use.
3. Enter the six digits shown by Space on **your own PC** in the browser. Confirm the account name and server. You can revoke a browser-paired device at `/space/connect.html`.
4. Open **This PC → Space**. Windows assigns the first available letter starting at D. Copy a file into a shared folder. Other members see it after the server finishes publishing it.

You can also use the website without installing a client. Each installation has its own server address, publisher key and account database.

<a id="team"></a>

## One folder for the group

Right-click the Space drive, choose **Создать общую папку**, give the folder a name and a quota, then select **Пригласить людей**. Set an expiry date, role and number of seats before sending the link. Anyone with the link can claim an unused seat.

| Access | What it allows |
| --- | --- |
| Reader | Browse, download and pin files for offline reading. |
| Editor | Add, replace, move and delete files. Restore archived versions at a file path in the shared folder. |
| Folder creator | Invite people and manage access to their own shared folder. The host sets a creation budget per account. |
| Server owner | Manage members, quotas, guest uploads, history and trash across the drive. |

A nested folder inherits its parent's access. Create separate shared folders for separate audiences. Closing a link prevents new joins. Remove a member to revoke their existing access. Copies already downloaded can remain on their PC.

<p align="center">
  <img src="assets/readme/panel.png" width="30.1%" alt="Space tray panel">
  <img src="assets/readme/versions.png" width="33.5%" alt="Previous versions · Предыдущие версии">
  <img src="assets/readme/watch.png" width="33.5%" alt="Notifications · Подписки">
</p>

<sub>Windows tray, file versions and a ZIP notification rule with demo data.</sub>

<a id="drop"></a>

## Send one file with Space Drop

You need write access to at least one folder to send files. Links expire in an hour, a day or a week, or stay open until revoked. [Server configuration](selfhost/README.md) controls storage limits.

1. Right-click a local file in Explorer or choose **Space Drop · Отправить файл** from the Space tray menu. The recipient only needs a browser.
2. Pick an expiry and a download limit. You can set a password or have the server delete its copy after the first download.
3. Choose **Создать и скопировать**. Send the link straight away. The recipient can watch the upload progress and download the file once it is ready. Keep Space running and leave the source file in place until the upload finishes.

Anyone with the link and its password, if set, can download that file. A password also hides the name, size and upload progress. Recipients can select **Уведомить о готовности** and keep the tab open for a notification. They get no access to the rest of the drive. Closing the link in Space Drop removes the server copy and leaves your original on the PC.

<a id="transfers"></a>

## Move a large folder and send one file first

Space can start uploading while Explorer is still copying files. Open **Передачи** in the tray, expand a folder and raise the priority of the file someone is waiting for. You can pause an individual upload at the next block boundary, retry a failed transfer or cancel it under **Ещё** and keep a local copy. Pauses and priorities survive a restart.

<p align="center">
  <img src="assets/readme/transfers.png" width="360" alt="Space transfer queue with per-file controls and folder groups">
</p>

| What you need | Where to find it |
| --- | --- |
| Check today's activity | **Передачи → История** shows uploads and reads. Windows protects up to 200 local records with DPAPI. The counters measure file activity and can differ from network usage. |
| Limit traffic during work hours | **Скорость и кеш → Другие лимиты по расписанию** sets one daily time window on this PC. It can cross midnight. |
| Shut down after an overnight upload | Confirm **Выключить ПК после отправки** for the current queue. A successful finish starts a 60-second countdown. Uncheck the box or close the Transfers window to cancel. |

## Read from the drive on a mobile connection

In the tray, turn on **Кеш на диске → Экономия трафика**. Small reads use 64 KiB blocks and Space stops fetching video ahead of playback. Pinned folders still sync. With the switch off, sustained playback can fetch one or two 512 KiB blocks ahead. Interactive reads get priority over background copies. Explorer image previews have a separate in-memory cache for file headers.

Pinned folders and frequently read blocks share a 5 GiB default disk budget. When free space drops below 512 MiB, Space discards the least recently used automatic blocks first. Pins and pending uploads are preserved. The upload queue needs additional space.

## Check a file in Explorer

Right-click a Space file and open **Space** to share it, open it in a browser or inspect its properties and status. For icons next to file names, choose **Значки статуса в Проводнике** in the tray and approve the Windows administrator prompt. Icons can indicate cloud storage, a local copy, an upload, a queued or paused file, an error or someone editing.

Windows limits the number of icon overlays and may require signing out and back in. The context menu works even if no icons appear.

## When two people save the same file

Space shows who has a file open for writing. Some editors only open a write handle while saving. The indicator is advisory and does not lock the file.

The Windows client sends the file version it saw. If that version has changed by the time the server publishes the upload, Space saves the second edit alongside the first with **конфликт** in its name. Compare both copies before removing one. This requires a compatible client and portal, plus room for both files. Other WebDAV clients and older builds may overwrite a file without checking its version.

Right-click a file and choose **Space → Предыдущие версии** to restore a separate copy. Editors can access up to 100 archived versions for that path, including versions from before they joined. The default retention window is 30 days, subject to the server's 32 GiB archive budget.

## Find a file or wait for it

| Action | Shortcut or command |
| --- | --- |
| Search filenames across accessible folders | **Ctrl+Shift+F** in the tray panel or **Ctrl+K** on the website. Continue the search to scan more folders. |
| Filter recent events by person or path | **Ctrl+F** in the panel. Select an event to locate the file in Explorer. |
| Favorite a folder | Right-click → **Space → В избранное**. Right-click the tray icon to open favorites. |
| Get notified when a file arrives | Choose **Уведомлять о файлах** on a folder. Enter a name such as `final.mp4` or a mask like `*.zip`. Include subfolders if needed. |
| Keep files offline | Choose **Всегда на этом ПК** and wait for **Готово**. Offline copies are read-only. |

Open **Центр уведомлений** in the tray to review up to 30 days of alerts or choose **Прочитать все** to mark them as read. You can toggle file activity, access changes, failed transfers, link downloads and the 90% quota warning individually. Favorites and file rules stay on this PC. Long disconnections or large bursts can leave gaps in the event feed.

<a id="server"></a>

## Run your own server

Use a Linux host with Docker Engine 28+, Compose 2.20+, Python 3.12+, a DNS record pointing to the host and TCP ports 80 and 443 open. Start in the project root. Replace the example domain. For a fresh install, edit the owner, folder sizes and sample members before running the installer.

~~~sh
cd selfhost
cp ../tools/access.example.json access.json
nano access.json
sudo python3 bootstrap.py drive.example.org
~~~

Caddy handles HTTPS. The Go portal serves the web app, permissions, history and resumable uploads. SFTPGo stores files and enforces access. The server operator can access the stored content.

Space Drop stores outgoing files in `$SPACE_SPOOL/send`. The defaults are 128 GiB in total (`SPACE_SEND_MAX_BYTES`) and 96 GiB per user (`SPACE_SEND_USER_BYTES`). Set these limits in bytes. Setting either to zero disables sending. The server removes unfinished uploads after 24 hours of inactivity.

In a private terminal, read the initial owner's entry in `selfhost/secrets/users.json`. Sign in at `https://drive.example.org/space/`. To upgrade an existing host, preserve the current configuration, volumes, policy, secrets and spool. Back them up together. Deploy the portal **before** updating clients and drain active transfers before a rollback. See [server operations in Russian](selfhost/README.md).

<a id="build"></a>

## Build and publish the Windows client

Use Windows x64, .NET Framework 4.8, [WinFsp 2.2](https://winfsp.dev/rel/) and Visual Studio Build Tools with MSVC x64 and the Windows SDK. The first release creates the publisher key on the build PC.

~~~powershell
.\client\release.ps1 -DefaultServer drive.example.org -OutputDirectory .\release\0.13.0 -InitializeKey
~~~

For future releases, omit `-InitializeKey`, keep the same publisher profile and choose a fresh output directory. Copy **Space.exe** and **update.json** from one build into `selfhost/downloads/` on the server. Publish the executable first and the manifest last. Never upload the signing key. The update signature verifies the release for installed clients. Windows Authenticode signing is separate.

<a id="tests"></a>

## Benchmarks and checks

Close Space windows and let transfers finish. After two minutes without drive activity, run `.\client\tests\MeasureIdle.ps1` in PowerShell. It takes 15 samples four seconds apart. Compare total working set, private working set and private committed bytes separately.

| Test | Result | Scope |
| --- | --- | --- |
| Tray idle, 0.13.0 | Mean working set 6.66 MiB, private working set 2.71 MiB, private commit 26.04 MiB | One Windows PC, 15 samples from 86 to 147 seconds after startup. Idle averages on 0.12.0 on the same PC were 59.62, 13.84 and 26.79 MiB respectively. |
| First access, 0.13.0 | 257 ms to list a directory after idle | One Windows directory read on a connected drive. Explorer rendering excluded. |
| Large folder, 0.13.0 | 1,394 KiB allocated, down from 7,422 KiB on 0.12.0 | Local WinFsp fixture, first 64 entries from a warm directory of 25,000 files. |
| File event, 0.9.0 | 215–256 ms, median 236 ms | 100 authenticated API listeners on one test network, measured from write acknowledgment. Explorer rendering excluded. |
| Concurrent saves, 0.10.0 | Both edits preserved, original restored separately | Two accounts and an isolated SFTPGo server. Checked all three files byte for byte. |

Use disposable test folders. The optional mount test uses a free drive letter and unmounts it afterward.

~~~powershell
go -C portal test -count=1 ./...
go -C transfer test -count=1 ./...
.\client\tests\run.ps1
Get-ChildItem .\client\tests\*Tests.ps1 | ForEach-Object { & $_.FullName }
.\client\tests\OfflineTests.ps1 -MountDrive
.\tests\UpdateTests.ps1
~~~

[MIT license](LICENSE) · [Transfer protocol](transfer/README.md) · [Web guide in Russian](portal/USAGE.md) · [Windows guide in Russian](GUIDE.ru.md)
