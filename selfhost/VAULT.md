# Connecting server backups

The owner dashboard at `/space/#backups` uses an external restic repository. The standard Compose setup leaves this integration off. It remains usable with the existing [offline archive commands](RECOVERY.ru.md). Those TAR files and restic snapshots have different formats.

## Prerequisites

1. On a Linux host use Python 3.11+ and restic. Protect the repository password, keep an independent recovery copy, and test a restore before scheduling backups. Prefer an independent machine and an append-only receiver. Administrators must monitor capacity and plan retention separately.
2. Provide an executable restic wrapper and a separate, fixed save command. The wrapper must accept restic arguments verbatim, allow `snapshots`, `ls` and `dump`, and write only the requested data to stdout. Load credentials from a private file outside the portal. The save command must wait for completion and return a nonzero exit status on failure. Serialize against scheduled saves. The dashboard can trigger the command once per minute, so use a non-disruptive save mechanism.
3. Save consistent database copies with the data, policy, account configuration, unfinished transfers, history and recovery material. Use a storage snapshot or coordinate writes if point-in-time consistency across services is required. The worker expects the storage root itself as a snapshot path, with ordinary folders under `spaces/<id>`, and a separate copy of the active access policy in the same snapshot. Use a stable restic host and tag for this installation only.
4. Set up a private directory on the host that only the worker and the portal can read and write. On a standard deployment the portal UID is 65532. Run the worker under that identity and keep executables, configuration and credentials outside this shared directory. Never mount the repository credentials, host filesystem or Docker socket in the portal.

## Example

Assume a scheduler runs the save command on the hour. The archived paths are `/srv/sftpgo/data` and `/policy/access.json`. Mount the empty private queue into the portal using a Compose override.

```yaml
services:
  portal:
    environment:
      SPACE_BACKUP_DIR: /backup-jobs
    volumes:
      - /var/lib/drive/jobs:/backup-jobs
```

Start the worker under a process supervisor on the host. Adapt all paths to the actual deployment. Only use trusted programs for the two executable arguments.

```sh
python3 vault_worker.py \
  --queue /var/lib/drive/jobs \
  --policy /opt/drive/selfhost/policy/access.json \
  --verified /var/lib/drive/last-verified \
  --restic /opt/drive/bin/repository \
  --save /opt/drive/bin/save \
  --host primary --tag hourly --interval 3600 \
  --storage /srv/sftpgo/data --saved-policy /policy/access.json
```

The scheduler is external. The interval in seconds estimates the next UTC boundary. Set `--limit` to the repository quota in bytes to show an estimate of compressed data added. This excludes metadata overhead and can differ from actual disk usage after pruning. Update the timestamp of `--verified` only after a successful independent verification, such as a complete `restic check --read-data`. Omit the file until then.

## Time Machine in 0.26.0

Upgrade the portal first. Wait for active jobs to finish, replace the external worker with this release's [vault_worker.py](vault_worker.py), preserve its permissions and arguments, then restart its supervisor. Check that the private queue's status.json advertises `tree: true` and an online repository. Older workers still provide single-file recovery. No snapshot migration is required.

The worker needs Python 3.11+ with sqlite3, private temporary space for its index and a restic wrapper supporting recursive JSON listings and `dump --archive tar`. Reserve twice the selected payload plus 1 GiB in the queue and sufficient destination quota. Each folder job allows 50,000 entries, a 32 MiB manifest and 64 GiB of content. Only plain files and directories are supported.

Compare a test folder and check added, changed and deleted paths. Matching size and modification time do not prove content equality. Recovery always publishes a new folder at the top level of the original share. Members see completed files immediately, even during a pause. Pausing publication can leave staging running. Resume with the same signed-in session before the job expires. If the portal restarts or the job expires, start a new copy and review the earlier partial folder separately.

## Restore semantics

The portal verifies the active owner's browser session and resolves the original root ID again before publishing a copy through WebDAV. It never writes directly into a user's storage directory. Only active ordinary shared roots appear. Workspace and private areas are excluded. The viewer lists up to 5,000 snapshots and 10,000 direct children per directory. For individual restores the worker stages one file at a time, up to 64 GiB, and reserves additional disk space for copying. Allow enough space for both the staged file and its destination. Jobs expire after two hours. Portal restarts can invalidate unfinished jobs.

Test with a disposable folder first. Restore a file, check its content and confirm that the original remains intact. Revoke access and test with an ordinary member as well. A trusted administrator must perform full server recovery and service failover separately.
