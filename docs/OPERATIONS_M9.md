# M9 Operations: Backup and Restore Check

This runbook covers the local Compose PostgreSQL 17 database and the private AES-GCM resume storage configured by `Storage:Root`. It creates a PostgreSQL custom-format dump, copies encrypted storage envelopes without decrypting them, and verifies a restore in a disposable isolated PostgreSQL 17 container.

The backup directory defaults to `${XDG_STATE_HOME:-$HOME/.local/state}/talentflow/backups`, outside the repository worktree, so this repository cannot stage it. Set `BACKUP_DIR` to another protected path outside the worktree when needed. Backup files contain production data and must be protected as sensitive data; the manifest contains only operational metadata and ciphertext hashes. The scripts refuse an in-repository destination.

## Prerequisites

- Bash, Docker Desktop with the Linux engine, `docker.exe`, Python 3, `sha256sum`, Git, and the .NET EF CLI (`dotnet ef`).
- A running Compose database named exactly `talentflow-db-1`, using PostgreSQL 17 and its Compose data volume.
- Set `STORAGE_ROOT` to the live `Storage:Root` directory. The script deliberately fails if it is missing, points to a symlink, contains symlinks, non-GUID filenames, or files without the supported `TFEN` AES-GCM envelope. It never guesses a storage path.
- Run from a checkout whose migrations build cleanly. The restore checker applies the repository migrations to the isolated copy and fails if the EF model has pending changes.

The scripts read the database/user names from the Compose container environment; they do not print or copy the database password. Application AES keys, JWT keys, and any other key material are never copied to the backup or written to the report. Storage KeyIds are included because they are needed to plan a separate key restore; KeyIds are identifiers, not keys.

## Routine backup

Pause writes to the API and background jobs first when a consistent database-plus-filesystem point-in-time copy is required. `pg_dump` gives a transaction-consistent database snapshot; a local filesystem copy cannot be made atomic with that snapshot while uploads/deletions continue.

```bash
export STORAGE_ROOT="/private/path/from/Storage:Root"
# Optional: export BACKUP_DIR="/secure/external/backup/location"
scripts/backup/backup.sh
```

The command prints a unique backup directory. Store that path in the operations record; do not put the dump in Git. It writes `database.dump` (`pg_dump -Fc`), `storage/` (the encrypted binary files), and `manifest.json`. The manifest lists file count, KeyIds, byte sizes, and SHA-256 for every encrypted file plus a SHA-256 for the database dump. It contains no filenames supplied by candidates, decrypted content, or key bytes. The backup directory is created with owner-only permissions.

## Restore check

Run this after every backup and on the agreed recovery cadence. It checks the dump and manifest, restores the database into a unique `postgres:17-alpine` container on a dedicated internal network with a random ephemeral localhost port and tmpfs data directory, applies EF migrations, runs a database sanity query, compares row counts for every application table and content checksums for critical tables, and rechecks the copied encrypted storage files against the manifest.

```bash
scripts/backup/restore-check.sh "/secure/external/backup/location/talentflow-<backup-id>"
```

The restore container is not attached to Compose's database network; it is the only container on a unique bridge network and its only published port is an ephemeral port bound to `127.0.0.1`. It has no bind mount or named Docker volume and receives no reference to `talentflow_pgdata`. The script checks those properties before restoring. A trap removes the unique container, dedicated network, and temporary working directory on success, failure, or interruption. It refuses to reuse an existing target name or a target that has a volume mount. The source container is queried read-only; the script never runs migrations or restore commands against it.

The report prints no table contents, row-level data, backup path, passwords, encryption keys, or candidate PII. Checksums stream database rows directly into SHA-256; the rows themselves are not displayed. Missing tables in a pre-migration source database count as zero rows, which permits checking a fresh local Compose database against the empty schema created by migrations.

`RPO_observed_seconds` is the age of the backup when restore checking begins. Treat it as a measured upper bound only when writes were paused or a coordinated storage snapshot was used. `RTO_seconds` is the elapsed restore-check time through schema, row-count, critical-table checksum, and storage-manifest checks. These measurements do not promise service recovery time; record restore size, infrastructure provisioning, and key recovery separately.

## Recovery and key handling

The database dump and encrypted binary copy are data backups, not a complete application recovery package. Keep AES-GCM keys in an approved external secret manager with a separately tested recovery procedure. Never add current or previous key bytes, JWT signing keys, `.env`, environment dumps, secret-manager exports, or decrypted resumes to backup artifacts, manifests, logs, or this document.

After restoring files to a private `Storage:Root`, restore the matching key set through the secret manager and verify every manifest KeyId is available before making the API writable. The restore-check validates envelope structure, KeyIds, and ciphertext SHA-256; it intentionally does not decrypt files or require access to encryption keys.

For key rotation, provision a new key ID and key in the secret manager, configure the new ID as current and retain old keys as previous keys for reads. Record the set of KeyIds present in each backup. Re-encrypt or expire old blobs only after all live blobs and retained backups no longer need the previous key, and after a successful restore test with the required key set. Destroy old keys only under the separately approved key-retirement procedure.

## Interruption and failure handling

- Interrupting `backup.sh` removes only its newly created incomplete backup directory; it does not stop or write to PostgreSQL.
- Interrupting `restore-check.sh` removes only the unique labeled disposable container, its dedicated network, and its temporary directory. If the process or Docker daemon is forcibly terminated before the trap runs, inspect the exact `talentflow-restore-check-*` name and `com.talentflow.restore-check=true` label, verify it has no volume mounts and is not `talentflow-db-1`, then remove only that disposable target and its `talentflow-restore-net-*` network.
- On checksum, migration, or count mismatch, mark that backup as failed and preserve the original backup for investigation. Do not “repair” it in place. Create a new backup after resolving the cause and repeat the restore check.
- Never attach the restore container to the Compose network, map the source data volume, change the source database name, or use the production endpoint as the migration target.

## Current topology limits and next steps

The local resume store is a filesystem directory with per-file AES-GCM envelopes. Database and filesystem operations are not one atomic transaction, and this topology is single-instance only. Run one API replica, pause writes during coordinated backup/restore, and do not treat local files as shared storage. Multi-instance deployment requires a private shared object-storage provider or equivalent durable storage with encryption, atomic lifecycle handling, and tested reconciliation before increasing replicas.

Rate limits are in memory per API instance; there is no Redis/shared limiter in this milestone. Multiple replicas therefore multiply effective quotas and split a caller's budget. Until a shared backend is implemented, enforce one active API instance. The interim deployment gate should use a PostgreSQL session advisory lock: one process holds a dedicated database session lock for the lifetime of the API, and startup/readiness fails closed if it cannot acquire it. The application does not yet acquire this lock itself, so an operator/deployment gate must enforce the singleton until that integration is implemented and tested. Ensure the supervisor releases the lock when the process exits and alert on unexpected lock loss; do not use a transaction-scoped lock. The eventual shared limiter should define quotas by policy plus authenticated identity or trusted client IP, and fail closed on sensitive routes when its backend is unavailable. Keep the one-replica gate until that backend and its cross-replica tests are deployed.

## Executed restore-check report

The following is the literal output captured from the local run. The local Compose database was empty (no application tables), and no `Storage:Root` was configured in local appsettings or process environment, so the run used a temporary empty storage directory. It validates backup/restore mechanics and migration startup, not recovery of populated candidate data.

```text
RESTORE_CHECK_REPORT
result=PASS
source=talentflow-db-1
restore_target=PostgreSQL-17-isolated-ephemeral
migrations_applied=13
sanity_query=PASS
table_counts=PASS (tables=46)
critical_table_checksums=PASS (tables=12)
storage_manifest=PASS (files=0, KeyIds=0)
RPO_observed_seconds=130
RTO_seconds=60
PII_or_key_material=not_printed
```
