<p align="center">
  <picture>
    <source media="(max-width: 600px)" srcset="assets/readme/compact.svg">
    <img src="assets/readme/drive.svg" width="100%" alt="Veldisk — a shared drive on your own server">
  </picture>
</p>

<p align="center">
  <strong>English</strong> · <a href="README.ru.md">Русский</a> &nbsp; · &nbsp; Windows 10/11 x64 &nbsp; · &nbsp; v0.26.0 &nbsp; · &nbsp; <a href="LICENSE">MIT</a>
</p>

<p align="center">
  <strong>Veldisk</strong> puts a shared drive next to C: in File Explorer.<br>Invite a group with one link. Everyone gets their own login and sees only the folders they can access.
</p>

<p align="center">
  <a href="#windows">Connect a PC</a> &nbsp; · &nbsp;
  <a href="#team">Share a folder</a> &nbsp; · &nbsp;
  <a href="#drop">Veldisk Drop</a> &nbsp; · &nbsp;
  <a href="#transfers">Transfers</a> &nbsp; · &nbsp;
  <a href="#updates">Updates</a> &nbsp; · &nbsp;
  <a href="#server">Self-host</a> &nbsp; · &nbsp;
  <a href="#build">Build</a> &nbsp; · &nbsp;
  <a href="#tests">Benchmarks</a>
</p>

<p align="center">
  <picture>
    <source media="(max-width: 600px)" srcset="portal/static/view-tray-en.png">
    <img src="portal/static/view-files-en.png" width="100%" alt="My drive in the Veldisk app">
  </picture>
</p>

<sub>Veldisk with demo data.</sub>

## Start a drive with one command

Use a Linux server with Docker and Compose 2.24.4+. Point a domain at the host and open TCP ports 80 and 443.

~~~sh
curl -fsSL https://github.com/1atex/Space/releases/download/v0.26.0/install.sh | sudo sh
~~~

Enter the domain, choose a data directory and open the URL printed in your terminal. The one-time code expires after 30 minutes. Set a password, name the cloud, set the folder quota and invite your team. [Proxy, upgrades and backups](#server).

## Veldisk Time Machine in 0.26.0

To recover yesterday’s project and keep today's edits, open **Time Machine** from the Windows tray as the owner, or choose **Backups** in the app or browser.

1. Choose the day and snapshot time. Open a folder and select **Compare with drive**. Changes are relative to the snapshot. The comparison uses paths, types, sizes and modification times, so matching metadata cannot guarantee identical content.
2. Check the file count, available space and destination. Choose **Restore folder → Create separate copy** to recover the entire selected folder, including empty directories.
3. Open the new folder at the top level of the original share. Current files stay in place. **Everyone with access to that share can see each file as it arrives.** Pause and resume within the same session. A pause waits for any in-flight temporary file write to finish. If the job expires after two hours or the portal restarts, start again. Completed files remain available.

![Comparing a sample project with a snapshot](assets/readme/time-machine-en.png)

Only active ordinary shares with a matching ID are eligible. Limits per folder restore are 50,000 entries, a 32 MiB manifest and 64 GiB of data. Self-hosters must [connect or update the external restic worker](selfhost/VAULT.md). The default install leaves it disabled. Older workers still support single files.

### A shorter tray menu

Right-click Veldisk or open the controls on its panel. Open the drive or app directly, or search across sections with **Ctrl+F**. Use the arrow keys and **Enter** to select a command and **Esc** to go back. **Settings and network** includes Eco mode and language. Time Machine appears for the owner.

![Windows tray menu for the owner](assets/readme/tray-menu-en.png)

The menu releases its controls on close. The Windows activity feed reads small fixed-length responses directly, avoiding an extra text buffer. Folder recovery runs on the server and uses a temporary SQLite index and paginated results.

## AutoSwarm

Pin a shared folder on a few PCs. The next person can fetch it from those PCs without entering pairing codes. Veldisk downloads any missing blocks from the server over HTTPS.

1. **As the owner**, open **My drive → AutoSwarm** in the app or browser. Enable up to 32 shared folders. Sharing is off by default. Workspaces and personal areas are excluded.
2. **On a source PC**, open **Offline and LAN → Local network → AutoSwarm** from the tray. Enable discovery, select folders to share and save. Only pinned versions are served. Set an upload cap of 1–128 MiB/s (0 for unlimited), pause until midnight or suspend uploads on battery.
3. **On the receiving PC**, enable AutoSwarm and leave all folders unchecked to download only. Pin the folder. **Transfers → AutoSwarm** shows the amount of pinned data received from peers and the server during the current mount.
4. Owners can block automatic transfers for all PCs of a member. Drive permissions and manual pairing are managed separately.

Use portal and Windows client 0.26.0 on a directly connected private or domain IPv4 subnet with the same outbound address as seen by the portal. AutoSwarm stops on Windows public networks. No extra public server port is required. When enabled, clients refresh discovery every 45 seconds and reconnect after a restart. Each new block requires the portal to authorize both users. Previously downloaded files stay with their recipients.

The portal offers up to eight sources. The client ranks them by recent throughput and current load, uses up to four at once and reuses TLS connections during the transfer. Disabling AutoSwarm stops its background timer.

[AutoSwarm panel with sample data](assets/readme/autoswarm-en.png)

### Sign-in and username capitalization

On a personal PC, select **Keep me signed in for 30 days**. The box is checked by default in the Windows app and unchecked in the browser. Sign in once after upgrading from an earlier version. Remembered sessions survive portal restarts. Other sessions last up to 12 hours or until the portal restarts. Signing in with a recovery code does not create a 30-day session.

Use **Sign out everywhere** in the account menu to sign out in the app and browsers. Drives in Explorer stay connected. Revoke separately paired PCs under **Devices**. Changing two-factor settings clears remembered sessions.

`Alex` and `alex` open the same account. Select your account name → **Username capitalization** to choose how it appears in the profile, member list and drive panel. Permissions, paths and internal usernames stay the same.

## Manual Swarm pairing

If several PCs already have a copy of a folder, a new member can download it from multiple sources. Veldisk remembers up to eight trusted PCs on one local network. When you pin a file, up to four sources send different 2 MiB blocks in parallel. Another source can take over a missing block if a PC disconnects. The client fetches remaining gaps from the server over HTTPS.

1. Update the portal and Windows clients to 0.26.0. On each source PC, pin the shared folder and let the download finish.
2. Open **Offline and LAN → Local network** in the tray panel. Select the local address and choose **Get code**. The single-use code expires after 10 minutes.
3. On the receiving PC, enter the code in the same section and choose **Add PC**. Repeat for other sources, then pin the folder on the receiving PC. The list shows how much data each source has sent.

**After a restart**, the client checks saved blocks against their SHA-256 digests and requests only missing ranges. This works for pinned downloads larger than 2 MiB with a strong ETag. A new file version starts a fresh download. Partial copies stay unavailable for reading.

The client checks only previously paired PCs at startup and every 30 seconds for up to eight hours. The portal must be reachable to check permissions and supply hashes. Pair again if a source or the portal restarts, an address changes or the session expires. **Forget PC** removes one source. **Stop all** ends sharing and clears the list.

[View the Swarm panel with demo data](assets/readme/swarm-en.png)

## Delta

**Delta reduces uploads from the Windows drive.** Save a changed file at the same path. For files of at least 8 MiB, the client checks 2 MiB blocks. The server looks for a match at the same offset in the previous version you can access or among blocks already received in this upload. It verifies the full SHA-256 digest before reusing a block. On a miss, the client sends the bytes as usual.

Open **Transfers** to see how much upload data you saved since the drive connected. In a local test, changing one byte in a 64 MiB file required uploading 2 MiB of file data. This excludes request overhead and reads of the original file. Shifting data, repacking or encrypting files can reduce savings. Web uploads and imports still use the previous transfer path.

## Veldisk Delivery in 0.22.0

Send a cut to the team and keep editing the next version in the same folder.

1. Wait for uploads to finish. Right-click a shared folder in File Explorer and choose **Veldisk → Send a snapshot**. In the app or browser, choose **Send package** from the folder menu.
2. Select members who already have access and choose a lifetime of 1, 7 or 30 days. Sending requires write access.
3. Open **Delivery → Sent**. Wait for **Available** before editing or deleting the originals. The server keeps a separate ZIP of the version you sent. If preparation fails, check free space and retry when the files stop changing.
4. Recipients open **Delivery → Inbox**, download the ZIP, check the contents and choose **Confirm**. File sizes and SHA‑256 hashes are available for verification. **Downloaded** means the server sent the entire archive. Each recipient confirms receipt separately.

Downloads support resuming. Each new request requires access. The sender can revoke a package. Copies already saved by recipients stay on their devices.

**Collect files from guests.** Select **Separate folders by sender** when creating an upload link. Each form session gets a separate folder even when two guests enter the same name. The owner can open the report of completed uploads from the people icon next to an active link. Guests supply their own names without verification. Reloading the page starts a new group.

## Access and devices in 0.21.0

- **What the member will see**. Preview direct and group permissions in invitations and access settings. Review lost folders and role changes before saving. Revoking access leaves already downloaded copies on the recipient’s PC.
- **Members → Devices**. Search by login, version or device code. People and installations are counted separately. Check the update channel, last version reported by the client, mount status and next scheduled check. Status becomes stale after ten minutes offline. Reports expire after 30 days.
- **Disconnect device**. Revoke a single sign-in approved through the browser. Password-based sign-ins require changing the account password.
- **First group**. In the tray menu, choose “Receive updates in the first group” to opt in to early releases. Installation still waits for open files and transfers.

## Windows app in 0.26.0

Choose **Open app** in the tray panel to upload files and folders, invite members, manage workspaces and links, or browse history, trash and backups. Available actions depend on your permissions. **Open drive** still opens File Explorer. To jump to a specific file, right-click it and choose **Veldisk → Open in Veldisk**.

| What you need | What to open |
| --- | --- |
| Explorer drive and app window | **Space.exe** from your server’s `/space/` page. The drive requires WinFsp. Builds with the publisher key receive signed updates. |
| App window only, without installing a driver | **Veldisk.exe** from the [GitHub release](https://github.com/1atex/Space/releases/tag/v0.26.0). Enter your server domain. Update this file manually. You can also run `Space.exe --app drive.example.org`. |
| Phone or browser access | Open `/space/` on your server. The English and Russian setup guide is at `/space/landing.html`. |

The app window requires Microsoft Edge WebView2 Runtime. Sign in the first time you open it and complete two-factor authentication if enabled. Each drive profile has its own session. Window-only mode keeps a separate session on this PC. On a shared computer, sign out before closing the window.

**After 90 seconds with the window minimized**, Veldisk checks whether it can release WebView2. It keeps the interface loaded during a transfer, backup or restore, while a form has unsaved changes or a dialog is open, when files are selected or when the search box contains text. If the portal cannot confirm that it is safe to unload, Veldisk leaves the interface running and checks again after 30 seconds.

Restore the window to return to the same section and folder. Veldisk rechecks access, loads the current data and restores the view, sort order and scroll position where possible. If 12 hours have passed since unloading or you switched accounts, the window opens **My drive**. If your session has expired, sign in again. Closing the window releases WebView2 immediately. The mounted drive and tray icon keep working.

## Server backups

Space is now **Veldisk**. Keep your existing drive letter, profile and links. The launcher retains the name **Space.exe** for compatibility with the updater.

As the owner, open **Time Machine** from the Windows tray or **Backups** in the app or browser. Check server availability, the latest snapshot, data verification and the next scheduled run. Storage use is estimated from compressed bytes added. Status refreshes about every five minutes.

1. Choose a day and snapshot time. Browse a shared folder. The view flags missing entries and differences in size, type or modification time. Matching metadata cannot prove identical contents.
2. Choose **Restore** on a file and confirm who will see it. A new copy appears at the top level of the original shared folder. Everyone with access can see it. The current file stays in place.
3. You can close the tab. Stay signed in until the job finishes. Choose **Create backup** for an extra snapshot.

Only active ordinary shared folders with matching IDs are eligible. Limits are 64 GiB per file and 10,000 entries per directory. Workspaces, personal areas and deleted roots are excluded. Self-hosters must [connect the restic worker](selfhost/VAULT.md). Snapshots provide point-in-time recovery. Server failover remains a manual operation.

## Access and memory

- **Guest PC.** Choose **Just this session** on first connection or run `Space.exe --guest drive.example.org`. Veldisk opens the HTTPS web drive without installing a client, mounting a disk or saving a Veldisk profile. The browser may keep cookies. Sign out on the website when you finish.
- **Phone.** Open your server’s `/space/` page. Select **Add Veldisk to Home Screen** on the sign-in page or in the account menu for iPhone or Android instructions. The shortcut opens the web drive and requires a connection. You may need to sign in again.
- **Restore test.** On a separate Linux machine, run `python3 backup.py rehearse /backup/space.tar --target /private/drill --expect DIGEST` from `selfhost` with the digest printed by `save`. Use a private, empty directory. This checks an archive made with Veldisk’s standard `backup.py save`, validates the extracted files, policy and SQLite databases, then removes the temporary copy. It does not activate a replacement server.

- **Memory.** The 8,192-entry cache index retained 1,321 KiB instead of 1,864 KiB in the x86 test (−29%). This measures the index alone. Eco mode also releases excess queue capacity after large batches.

## Transfers and notifications in 0.16.0

**Tell someone about a file.** Upload a file to a shared folder. When the upload finishes, choose **Notify about file** in the web file menu or **Notify someone** in the Veldisk menu in File Explorer. Pick a recipient and confirm. They see your name and the file path. Only people who already have access can receive the notification. Folder permissions stay the same.

**Choose which alerts to receive.** Open the bell and select **Settings**. **Files for me** is on by default. Turn on **All new files** to hear about other uploads. To silence the inbox, select **Turn all off** and save. These preferences follow your account across devices. Web alerts appear while Veldisk is open.

**Move files and settings.** Right-click Veldisk in the Windows tray and choose **Transfers and backups**. Review the preview before starting. You can skip existing files, keep both copies or confirm replacements.

<p align="center"><img src="assets/readme/migration-en.png" width="448" alt="Reviewing a folder transfer in Veldisk"></p>

| Task | How it works |
| --- | --- |
| Upload a folder from your PC | Veldisk copies the contents of the local folder, including empty directories, into the selected folder. People with access see the uploaded files. The server records the upload time. |
| Save an independent copy | Choose a local folder or ZIP64. Veldisk verifies the contents and writes a SHA-256 manifest. To resume a stopped folder transfer, select the same folders again. ZIP exports restart from scratch. Keep a separate [full server backup](selfhost/README.md#backup). |
| Move to another PC | Use **Transfer settings** to export server addresses, usernames, active profile preferences, favorites and offline paths. Choose **Import settings** on the new PC's sign-in screen. Sign in again and confirm. Keep the file private as it contains readable paths and usernames. Passwords, keys and cache data stay on the original PC. |
| Move a team | As the owner, open **People → Transfer team** in the browser. Import CSV or JSON up to 1 MiB, match existing accounts and review the permission changes. Import adds groups, shared folders and access. Move files, workspaces and user accounts separately. |

In **Members**, search by name or username, see who accepted new invitations and check when a Windows client last confirmed mounting the drive. Mount confirmations require client 0.16.0. Upgrade the portal to 0.26.0 before distributing the new client.

## Manage folders

Choose **Open app** in the Windows tray panel. Select **My drive** in the app or browser. Choose **Create shared folder** for a separate list of members. Inside a folder, **New folder** creates a subfolder that inherits its parent's access.

| Task | How to do it |
| --- | --- |
| Check what someone can see | Select **Check access** and a username. The owner sees the folders, roles and groups that grant access. |
| Rename or resize a shared folder | Choose **…** next to its name. Finish transfers before renaming. The previous name stays reserved and public links close. A quota cannot be reduced below current usage. |
| Reuse a folder layout | Choose **… → Save as template**. Owners can copy up to 256 subfolders and 16 levels. Files, members, permissions and links stay behind. Removing a template keeps every folder created from it. |
| Hide a folder from your home screen | Choose **… → Hide for me**. This affects the current browser only. Use **Hidden** to bring it back. |
| Remove a shared folder for everyone | The owner chooses **… → Archive folder** and reviews who will lose access. The folder still uses space during the 30-day retention period. In **Archive**, confirm its name to delete permanently or restore it under a new name for the owner alone. |

Archiving revokes access and closes links and entire invitations that included the folder. Downloaded copies may remain on devices. If a member would lose their last folder, give them access to another one first. You can hide the last shared folder on a drive. New installations start with one folder and its owner.

### Files in the app and browser

Inside a folder, switch between list and tile views and sort by name, date or size. Drag a folder from Explorer or choose **Upload folder**. Browser folder pickers can omit empty directories. To keep them, use drag and drop in a supported browser or File Explorer.

Select several items and choose **Download ZIP**. Right-click for properties or favorites. **Recent** and **Favorites** stay in this browser for the current username. Shortcuts include Ctrl+A, Ctrl+C, Ctrl+X, Ctrl+V, F2, Delete and Esc. Check the destination audience before moving across shared folders. A name conflict stops the batch and keeps completed changes.

For self-hosted upgrades, back up your installation, [update the portal](selfhost/README.md#upgrade-015), then publish the client. Older clients may have stored paths without a folder ID. Never reuse a retired name manually.

## Notify people when a folder is ready

Explorer can finish copying before the last file reaches the server. With Veldisk 0.14.0, you can ask for one notification after the server verifies the versions of the files you selected.

1. Copy your files to a shared folder and let Explorer finish. Close files you are editing.
2. Right-click the folder and choose **Veldisk → Notify when ready**. You can also select a folder in **Transfers → More**.
3. Choose people who already have access. To notify the whole group, click **Select all** and check the recipient count. Keep Veldisk running until delivery. Check progress under **Folder notifications** in the tray.
4. Recipients can open the folder from **Notification center** in Windows or **Notifications → Open folder** in the top bar on the web.

Veldisk records the files and subfolders present when you start the check. Later additions are outside that batch. The notification confirms availability on the server. It cannot detect files Explorer skipped before the check, or tell you who downloaded them.

If the connection drops, Veldisk keeps the request on this PC and retries. In **Transfers**, select a folder and choose **More → Retry failed uploads**. Manual pauses are preserved. If a version changed or someone lost access, review the details in **Folder notifications**, cancel the old notification and create a new one. Cancelling it leaves the files intact.

Requires write access and a 0.14+ server. Each request supports up to 10,000 files, 1,024 subfolders, 200 recipients and an 8 MiB file list. The server keeps a delivery receipt for 30 days to prevent duplicate alerts. Other people can still see each file as it arrives.

### Memory and transfer integrity

Resumable uploads from the 0.14 client include a SHA-256 checksum per chunk. A 0.14 server rejects mismatched bytes before advancing the saved offset. These checks cover the upload path to the portal. They do not replace backups or an end-to-end file comparison. Earlier clients can still upload. Small writes use a 64 KiB staging buffer that grows up to 2 MiB. File copies share a reusable 128 KiB buffer when available. Eco mode drops the cached buffer after idle.

## Appearance and language

The Windows tray panel opens in the center of the work area on the monitor under the pointer. It stays centered as transfers and recent activity change its height. Click **Open drive** for File Explorer. The drive card shows the percentage used and the free space remaining. See [Updates](#updates) to check your version or resolve a delay. Folder management requires server 0.15.0.

The Windows app and web portal use a dark Fluent 2 theme. On Windows 11 22H2 or later, Veldisk requests Mica for the native window frame. The tray panel stays opaque. The blue button highlights the primary action. After copying files, open **Transfers** in the tray panel to check what has reached the server.

The Windows app and website support English and Russian. On first use, Russian system or browser settings select Russian. Other languages default to English. Choose **Settings and network → Language / Язык** in the tray or use the language button on the website. Each device and browser saves its own preference. Reopen existing windows to apply changes. Virtual workspace labels change on the next mount to keep open paths valid. File and folder names stay as entered.

## Eco mode

The drive cache and the app window have independent timers. The 90-second timer works in both Windows builds, even with Eco mode off. Restoring the window resets its timer.

After 45 seconds without drive or tray panel activity, Veldisk releases read buffers, thumbnails and in-memory directory indexes. The drive stays mounted. Open a folder or file from Explorer or any other app to resume. Checking volume properties alone leaves the drive idle.

Transfers and client updates postpone idle mode. The client still receives file and permission changes. With a 0.13 server it skips intermediate progress reports for other people's uploads. After clearing its caches, Veldisk asks Windows once to trim its working set. The first access may take a little longer. Memory usage depends on the workload and has no hard cap.

Eco mode is on by default. For faster first access, right-click the Veldisk tray icon and clear **Eco mode**. The setting persists on this PC. Offline files and the upload queue stay on disk.

<a id="updates"></a>

## Updates and access

**Check your version.** Click the Veldisk tray icon. The bottom of the panel shows the installed version and the time of the last successful check, or explains a delay or error. Choose **Check now** to contact the server immediately.

With a publisher key, the 0.26.0 drive client checks at startup and then hourly. Opening the tray panel triggers another check if at least five minutes have passed since the previous attempt. If a check fails, Veldisk tries again after five minutes.

| What you see | What to do |
| --- | --- |
| The server offers 0.19.0 but the PC still runs 0.18.0 | Version 0.18.0 checks every six hours. Right-click the tray icon and choose **Check for updates**. |
| The update downloaded but the version is unchanged | Wait for transfers to finish. Close files on the drive and close the app window, even if it has been minimized for a while. Dismiss the tray menu. The drive reconnects briefly. |
| Server unavailable | Check that your server’s `/space/` page opens. Choose **Retry** when the connection returns. |
| Build verification failed | Ask the publisher to check the release files and signing key before retrying. |
| Manual updates | Choose **Veldisk-manual.zip** for the drive or **Veldisk.exe** for the window. Official **Space.exe** verifies updates from its own publisher on any storage server. |

The server owner can open **Members** to check which installations are up to date. **Update available** filters by available version. **Needs attention** shows failed updates and outdated installations that require a manual update. A person with multiple PCs appears once, with the most urgent issue first. Counts refer to installations per account seen in the last 30 days.

Starting with 0.12, the client reports a short status code alongside its version. This field contains no paths, PC names or error messages. The portal hides the status after ten minutes without a report. Older clients still show their version and last contact.

| Task | Where to go |
| --- | --- |
| Give the team access | In **Members → Groups → Create group**, select people, folders and roles. A group can include up to 200 people and 64 folders. Workspace folders have separate membership. |
| Remove access | Remove the person from the group and check their individual permissions and other groups. The highest granted role applies. |
| Disconnect a PC | Open **Members → Devices** to revoke a browser-paired device. This stops new requests from that device. Local copies remain on the PC. |
| Check server health | Open **Members → Server**. Every five seconds the view refreshes free space on the spool disk, folder quotas, transfers, portal memory and CPU, requests and HTTP 5xx errors. File storage may use another disk. |

### Protect your account

Open **Two-factor authentication** in the account menu. Confirm your password, scan the QR code with a TOTP authenticator and enter the six digits. Keep the eight single-use recovery codes somewhere safe, separate from your phone. After signing in with a recovery code, you have five minutes to issue fresh codes or disable two-factor authentication by confirming your password.

Previously approved devices keep their access. If you connected using a password, pair the PC in the browser. Password-only WebDAV stops working for protected accounts.

### Switch servers

Right-click the tray icon and choose **Servers and accounts → Add server or account**. Enter a domain, an address with a port or an HTTPS Veldisk link. Accept the invitation in the browser first. The client takes only the server address from the link.

<p align="center"><img src="assets/readme/welcome-en.png" width="360" alt="Connect to a Veldisk server"></p>

Veldisk stores up to 16 encrypted profiles on Windows. One drive is active at a time. Each profile has its own cache and queue. Close open files and wait for transfers to finish before switching. The official client checks its publisher for signed updates on any storage domain. The manual ZIP requires manual updates.

### Back up the server

For the standard Linux Docker Compose installation, run `sudo python3 backup.py save /mnt/backup/space.tar` in `selfhost`. Services stop during the copy and restart before the archive check. Store this archive on protected media. It contains files, passwords and authentication keys. [Verify and restore onto a clean server](selfhost/README.md#backup).

<a id="windows"></a>

## Connect a Windows PC

1. Open the invitation from your host. Sign up or choose **I already have an account** to add the folder to an existing account.
2. Get **Space.exe** from `/space/` or the [release](https://github.com/1atex/Space/releases/tag/v0.26.0). Everyone can use the same file. Enter your drive domain. Windows may ask to install WinFsp on first use.
3. Enter the six digits shown by Veldisk on **your own PC** in the browser. Confirm the account name and server. You can revoke a browser-paired device at `/space/connect.html`.
4. Open **This PC → Veldisk**. Windows assigns the first available letter starting at D. Copy a file into a shared folder. Other members see it after the server finishes publishing it.

You can also use the website without installing a client. Each installation has its own server address, publisher key and account database.

<a id="team"></a>

## One folder for the group

Right-click the Veldisk drive, choose **Create shared folder**, give the folder a name and a quota, then select **Invite people**. Set an expiry date, role and number of seats before sending the link. Anyone with the link can claim an unused seat.

| Access | What it allows |
| --- | --- |
| Reader | Browse, download and pin files for offline reading. |
| Editor | Add, replace, move and delete files. Restore archived versions at a file path in the shared folder. |
| Folder creator | Invite people and manage access to their own shared folder. The host sets a creation budget per account. |
| Server owner | Manage members, quotas, guest uploads, history and trash across the drive. |

A nested folder inherits its parent's access. Create separate shared folders for separate audiences. Closing a link prevents new joins. Remove a member to revoke their existing access. Copies already downloaded can remain on their PC.

<p align="center">
  <img src="portal/static/view-tray-en.png" width="30.1%" alt="Veldisk tray panel">
  <img src="assets/readme/ready-en.png" width="33.5%" alt="Choose recipients">
  <img src="assets/readme/alerts-en.png" width="33.5%" alt="Notification preferences">
</p>

<sub>Windows tray, folder recipients and notification preferences with sample data.</sub>

<a id="drop"></a>

## Send one file with Veldisk Drop

You need write access to at least one folder to send files. Links expire in an hour, a day or a week, or stay open until revoked. [Server configuration](selfhost/README.md) controls storage limits.

1. Right-click a local file in Explorer or choose **Veldisk Drop · Send file** from the Veldisk tray menu. The recipient only needs a browser.
2. Pick an expiry and a download limit. You can set a password or have the server delete its copy after the first download.
3. Choose **Create and copy**. Send the link straight away. The recipient can watch the upload progress and download the file once it is ready. Keep Veldisk running and leave the source file in place until the upload finishes.

Anyone with the link and its password, if set, can download that file. A password also hides the name, size and upload progress. Recipients can select **Notify me when ready** and keep the tab open for a notification. They get no access to the rest of the drive. Closing the link in Veldisk Drop removes the server copy and leaves your original on the PC.

<a id="transfers"></a>

## Move a large folder and send one file first

Veldisk can start uploading while Explorer is still copying files. Open **Transfers** in the tray, expand a folder and raise the priority of the file someone is waiting for. You can pause an individual upload at the next block boundary, retry a failed transfer or cancel it under **More** and keep a local copy. Pauses and priorities survive a restart.

<p align="center">
  <img src="assets/readme/transfers-en.png" width="360" alt="Veldisk transfer queue with per-file controls and folder groups">
</p>

| What you need | Where to find it |
| --- | --- |
| Check today's activity | **Transfers → History** shows uploads and reads. Windows protects up to 200 local records with DPAPI. The counters measure file activity and can differ from network usage. |
| Limit traffic during work hours | **Speed and cache → Schedule different limits** sets one daily time window on this PC. It can cross midnight. |
| Shut down after an overnight upload | Confirm **Shut down PC after upload** for the current queue. A successful finish starts a 60-second countdown. Uncheck the box or close the Transfers window to cancel. |

## Read from the drive on a mobile connection

In the tray, turn on **Disk cache → Data saver**. Small reads use 64 KiB blocks and Veldisk stops fetching video ahead of playback. Pinned folders still sync. With the switch off, sustained playback can fetch one or two 512 KiB blocks ahead. Interactive reads get priority over background copies. Explorer image previews have a separate in-memory cache for file headers.

Pinned folders and frequently read blocks share a 5 GiB default disk budget. When free space drops below 512 MiB, Veldisk discards the least recently used automatic blocks first. Pins and pending uploads are preserved. The upload queue needs additional space.

## Check a file in Explorer

Right-click a Veldisk file and open **Veldisk** to share it, open it in a browser or inspect its properties and status. For icons next to file names, choose **File status icons in Explorer** in the tray and approve the Windows administrator prompt. Icons can indicate cloud storage, a local copy, an upload, a queued or paused file, an error or someone editing.

Windows limits the number of icon overlays and may require signing out and back in. The context menu works even if no icons appear.

## When two people save the same file

Veldisk shows who has a file open for writing. Some editors only open a write handle while saving. The indicator is advisory and does not lock the file.

The Windows client sends the file version it saw. If that version has changed by the time the server publishes the upload, Veldisk saves the second edit alongside the first with **conflict or конфликт** in its name. Compare both copies before removing one. This requires a compatible client and portal, plus room for both files. Other WebDAV clients and older builds may overwrite a file without checking its version.

Right-click a file and choose **Veldisk → Previous versions** to restore a separate copy. Editors can access up to 100 archived versions for that path, including versions from before they joined. The default retention window is 30 days, subject to the server's 32 GiB archive budget.

## Find a file or wait for it

| Action | Shortcut or command |
| --- | --- |
| Search filenames across accessible folders | **Ctrl+Shift+F** in the tray panel or **Ctrl+K** on the website. Continue the search to scan more folders. |
| Filter recent events by person or path | **Ctrl+F** in the panel. Select an event to locate the file in Explorer. |
| Favorite a folder | Right-click → **Veldisk → Add to favorites**. Right-click the tray icon to open favorites. |
| Get notified when a file arrives | Choose **Notify about files** on a folder. Enter a name such as `final.mp4` or a mask like `*.zip`. Include subfolders if needed. |
| Keep files offline | Choose **Always on this PC** and wait for **Ready**. Offline copies are read-only. |

Open **Notification center** in the tray to review up to 30 days of alerts or choose **Mark all as read** to mark them as read. You can toggle file activity, access changes, failed transfers, link downloads, folder readiness and the 90% quota warning individually. Favorites and file rules stay on this PC. Long disconnections or large bursts can leave gaps in the event feed.

<a id="server"></a>

## Run your own server

**New installations.** Use Linux x86-64 or ARM64, local Docker Engine 28+, Compose 2.24.4+, curl, sha256sum, awk and mktemp. The installer checks release files against SHA-256 sums, loads prebuilt Veldisk images and starts SFTPGo and Caddy. Allow access to GitHub and Docker Hub. Docker users can omit `sudo`, which changes the installation directory from `/opt/veldisk` to `~/.local/share/veldisk`.

For a dedicated server, use the command at the top. If Nginx already handles HTTPS, replace the domain and data path below. For Traefik use `--proxy traefik`.

~~~sh
curl -fsSL https://github.com/1atex/Space/releases/download/v0.26.0/install.sh | sudo sh -s -- --domain drive.example.org --data /mnt/storage/veldisk --proxy nginx
~~~

External mode prints an example for your proxy and leaves existing rules untouched. Forward every path and WebDAV method to `http://127.0.0.1:19843`, preserve Host and allow large uploads. In the default mode Caddy manages the certificate.

**First login.** Open `https://drive.example.org/space/setup.html`. Replace an expired code with `sudo /opt/veldisk/veldisk setup-code`. Activation disables the code. Storage defaults to `/opt/veldisk/data`. Use a dedicated empty directory. The server operator can access stored files.

~~~sh
sudo /opt/veldisk/veldisk status
sudo /opt/veldisk/veldisk doctor
sudo /opt/veldisk/veldisk logs --follow
sudo /opt/veldisk/veldisk backup --archive team.tar
~~~

**Maintenance.** A backup stops services during the copy, then starts them again. The archive under `data/backups` includes secrets and is unencrypted. Keep a protected copy off-host. To restore, put only `backups/team.tar` under a fresh data directory. Append `-s -- restore --domain drive.example.org --dir /opt/veldisk-new --data /srv/new --archive team.tar` after `sudo sh` in the install command. Free the required ports first. To upgrade, use the newer release script with `-s -- update --dir /opt/veldisk` after a backup. Run `sudo /opt/veldisk/veldisk rollback` to switch to the previous compatible server release, keeping current data. Repeating install preserves the existing version and data. For existing source deployments keep the original Compose project, volumes, secrets and settings. Rebuild the portal before updating clients.

**Client channels.** Official Space.exe gets signed updates from `s3.latexlab.space` regardless of the storage domain. Update requests carry no account passwords or files. Choose Veldisk-manual.zip for manual updates. To use your own publisher, build with your key as described below. That client checks for updates only on the configured host.

### Server upgrades

For a **0.20.0 package installation**, preview the plan first. Repeat without `--plan` during your maintenance window once users finish transferring files.

~~~sh
curl -fsSL https://github.com/1atex/Space/releases/download/v0.26.0/install.sh | sudo sh -s -- update --plan
~~~

Starting with 0.21.0 the installed CLI checks for the latest stable release.

~~~sh
sudo /opt/veldisk/veldisk update --plan
sudo /opt/veldisk/veldisk update --wait 10m
~~~

The CLI checks volume identity, backup space, layout and signs of active transfers. Services stop while the archive is created and verified. If the candidate fails checks, the CLI attempts to restart the previous compatible services while keeping current data. Keep a protected copy off-host. Existing source deployments should rebuild in their original Compose project. [Client rollout controls](client/ROLLOUT.md).

Use `client/tests/MeasureIdle.ps1` to sample memory. `TotalWorkingSetMiB` adds the tray, its window and WebView2 processes. Measure closed, minimized and active windows separately.

<a id="build"></a>

## Build and publish the Windows client

Use Windows x64, .NET Framework 4.8, [WinFsp 2.2](https://winfsp.dev/rel/) and Visual Studio Build Tools with MSVC x64 and the Windows SDK. The first release creates the publisher key on the build PC.

~~~powershell
.\client\release.ps1 -DefaultServer drive.example.org -OutputDirectory .\release\0.26.0 -InitializeKey
~~~

For future releases, omit `-InitializeKey`, keep the same publisher profile and choose a fresh output directory. Copy **Space.exe** and **update.json** from one build into `selfhost/downloads/` on the server. Publish the executable first and the manifest last. Never upload the signing key. The update signature verifies the release for installed clients. Windows Authenticode signing is separate.

The build script downloads a pinned WebView2 SDK from NuGet and verifies its SHA-256 digest. Run `.\client\build.ps1 -AppOnly -Output Veldisk.exe` to build the window-only version. It omits the WinFsp installer and Explorer extension. To test the window against a local test server, run `.\client\tests\DesktopTests.ps1 -Smoke` on a PC with WebView2 Runtime.

<a id="tests"></a>

For Windows Authenticode, supply both `-SigningThumbprint` and `-TimestampServer` to build.ps1 or release.ps1. The certificate must be available in the current user's personal store. Signing and timestamp verification run before the release manifest is generated. The default build only signs the update manifest when release.ps1 runs.

## Benchmarks and checks

Close the app window and tray panel, keep the mounted drive running and let transfers finish. After two minutes without drive activity, run `.\client\tests\MeasureIdle.ps1` in PowerShell. It takes 15 samples four seconds apart. Compare total working set, private working set and private committed bytes separately.

| Test | Result | Scope |
| --- | --- | --- |
| Cache index, 0.15.0 | 1,864 KiB, down from 4,711 KiB (−60%) | Windows x86 synthetic test with 8,192 entries. Measures managed memory retained by the index after GC. Measure the idle process working set separately. |
| Folder readiness, 0.14.0 | 10,000 files in one directory listing request | Local portal test with a WebDAV fixture. Subfolders need separate requests. |
| Notifications, 0.14.0 | 40 recipients, no duplicates after retry | Local API test with separate accounts. Client polling and rendering excluded. |
| File copy buffers, 0.14.0 | 128 KiB retained across eight successive worker threads, down from 1,024 KiB | Local x86 Windows benchmark. Eco trim released the remaining buffer. Simultaneous copies can use more. |
| Upload allocations, 0.14.0 | 12 MiB allocated in total, down from 192 MiB | 96 separate runs with one 96 KiB file each. This measures cumulative buffer allocations, not the process working set. |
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
