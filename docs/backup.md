# Backing up and restoring Nabu

A backup holds everything Nabu keeps (DEP-09, ADR 0051):

- SQL Server's own backups of Nabu's database and its audit database. They are copy-only, so they do not disturb a
  backup routine your database administrator already runs.
- Every stored file (screenshots, exports), byte for byte. Encrypted files stay encrypted: keep
  `Storage__Encryption__Key` safe and apart from the backups, as nothing can open the files without it.
- A `manifest.json` that says what is in the backup: the version of Nabu that made it, its last database change, and
  the SHA-256 checksum of every file, the two database backups included.

With the databases on Azure SQL Database, Azure backs them up and a backup holds the files and the time to restore the
databases to: see [Azure SQL Database](#azure-sql-database).

A backup can also be sealed to a post-quantum public key, so that the server can make backups but only whoever holds
the private key can restore them: see [Sealed with ML-KEM](#sealed-with-ml-kem).

To move one workspace to another server, or keep a copy of one workspace, use a workspace file instead
([workspace-export.md](workspace-export.md)): a backup always restores the whole server.

A backup has two places, because SQL Server runs on its own machine ([install.md](install.md#your-sql-server)):

- **The files and the manifest** go in the `backups` Docker volume on the Nabu server, one folder per backup, named
  `nabu-yyyyMMdd-HHmmss`.
- **The database backups** are written by SQL Server on its own machine, into the folder `Backup__SqlServerPath` names
  in `deploy/.env` (for example `/var/opt/mssql/backup` on Linux or `D:\NabuBackups` on Windows; the folder must exist
  and SQL Server's service account must be able to write to it): `nabu-yyyyMMdd-HHmmss-Nabu.bak` and
  `nabu-yyyyMMdd-HHmmss-NabuAudit.bak`.

The `tools` service runs the commands: it starts only when asked, and like `provision` it is given the SQL Server
administrator's login, which the web server never has.

## Backing up

```bash
docker compose --profile tools run --rm tools backup
```

The server keeps running. The command ends with the backup's name. Copy the volume's contents somewhere safe, for
example:

```bash
docker run --rm -v nabu_backups:/backups -v "$PWD":/out alpine tar czf /out/nabu-backups.tar.gz -C /backups .
```

Copy the two `.bak` files from SQL Server's backup folder too, with your usual tools on that machine. Always keep a
backup's folder together with its two `.bak` files: a restore needs all three.

## Backing up on a schedule

Run the backup every night, keep two weeks of backups, and copy them off the server: a backup on the same disk does not
survive the disk.

### Docker

A systemd timer is described in [the installation guide](install.md#every-night): it backs up at 02:30 and removes
backups older than 14 days. With cron instead, add this line to root's crontab (`sudo crontab -e`), with the path of
your `deploy` folder:

```cron
30 2 * * * cd /home/nabu/Nabu/deploy && /usr/bin/docker compose --profile tools run --rm tools backup >> /var/log/nabu-backup.log 2>&1 && find /var/lib/docker/volumes/nabu_backups/_data -maxdepth 1 -name 'nabu-*' -mtime +14 -exec rm -rf {} +
```

Then copy `/var/lib/docker/volumes/nabu_backups/_data` elsewhere after each run, for example with `rsync` or `rclone`
from another cron line.

## Restoring

Restoring replaces both databases and puts the backup's files back. Stop the web server first:

```bash
docker compose stop web
```

```bash
docker compose --profile tools run --rm tools restore nabu-20261207-120000 --yes
```

```bash
docker compose up -d
```

The backup's folder must be in the `backups` volume, and its two `.bak` files in SQL Server's backup folder
(`Backup__SqlServerPath`), as the backup left them.

**Every file is checked first.** Before it changes anything, the restore checks every file of the backup against the
checksums in its manifest, and asks SQL Server to check both database backups (`RESTORE VERIFYONLY ... WITH
CHECKSUM`). If a file is missing or has changed, or a database backup is damaged, it restores nothing and lists what
is wrong:

```text
The restore failed: Backup nabu-20261207-120000 does not match its manifest, so nothing was restored:
- files/sha256/0b017bd2....webp: changed (SHA-256 5f1c..., the manifest says 0b01...)
- files/sha256/77a0c1e9....webp: missing
Restore another backup, or copy this one again from where you keep its copies.
```

- **Older backups.** A backup made by an older version of Nabu can be restored: the server applies the newer database
  changes as it starts. Backups made before v1.0 have no checksums: their files are checked by their number and size,
  which is what their manifest says, and their databases by SQL Server.
- **Newer backups.** A backup made by a newer version is refused: restore it with that version or a newer one.
- **Another server.** Restoring works on a new server too, and onto another SQL Server. Install Nabu with the same
  `deploy/.env` (the same `Storage__Encryption__Key`; change `SQL_SERVER` and `SQL_ADMIN_CREDENTIALS` for another
  SQL Server), copy the backup's folder into its `backups` volume and the two `.bak` files into SQL Server's backup
  folder, then restore. Nabu's own login is created on that SQL Server if needed and linked to the restored databases
  again as part of the restore.
- **Extra files.** Files in the store that are not in the backup are left where they are; the storage clean-up removes
  them once nothing uses them. Files in the backup's folder that its manifest does not list are not restored.

**How the database backups are checked.** SQL Server writes the database backups on its own machine, where Nabu
cannot read them, so SQL Server works out their SHA-256 too, as it reads them in full. It cannot for a backup larger than
2 GB: the backup command then says so, and that database backup is checked by SQL Server's own checksums only.

## Azure SQL Database

With the databases on Azure SQL Database ([install.md](install.md#azure-sql-database), ADR 0086), Azure backs
them up itself and keeps every point in time for the retention you set on the server (7 days by default, up to 35;
longer with long-term retention). SQL Server's `BACKUP DATABASE` does not exist there. So on Azure SQL:

- **`backup`** copies the stored files, with their checksums, as everywhere else, and records in the manifest the time
  to restore the databases to (`azurePointInTimeUtc`, taken just before the files are copied, so the databases never
  name a file the backup lacks). The backup has no `.bak` files. Its last line says the time:

  ```text
  To restore it: restore Nabu and NabuAudit with Azure's point-in-time restore to 2026-12-13T02:00:04Z, then: restore nabu-20261213-020000 --files-only --yes (docs/backup.md).
  ```

- **Restoring** is two steps, with the web server stopped (`docker compose stop web`):
  1. Restore both databases to that time with Azure's point-in-time restore. Azure restores to a new database, so
     restore each under a new name, then swap the names:

     ```bash
     az sql db restore --resource-group nabu --server nabu-sql --name Nabu --dest-name Nabu-restored --time 2026-12-13T02:00:04Z
     ```

     ```bash
     az sql db restore --resource-group nabu --server nabu-sql --name NabuAudit --dest-name NabuAudit-restored --time 2026-12-13T02:00:04Z
     ```

     Then rename `Nabu` to `Nabu-old` and `Nabu-restored` to `Nabu` (Azure portal, or `ALTER DATABASE ... MODIFY
     NAME` in `master`), the same for `NabuAudit`, and delete the old ones when all is well.
  2. Put the files back:

     ```bash
     docker compose --profile tools run --rm tools restore nabu-20261213-020000 --files-only --yes
     ```

     It checks every file against the manifest first, as above, and links Nabu's login to the restored databases'
     users again. Then `docker compose up -d`.

- A plain `restore <name> --yes` of such a backup, or of a SQL Server backup onto Azure SQL, changes nothing and prints
  these steps. To move from SQL Server to Azure SQL, move the databases with a BACPAC (`SqlPackage /Action:Export`
  and `/Action:Import`), then restore the files with `--files-only`.
- Keep Azure's retention at least as long as you keep Nabu's backups: a backup's files are no use once its point in
  time is gone.

## Sealed with ML-KEM

With `Backup__MlKemPublicKeyPath` set to an ML-KEM-768 public key (FIPS 203, post-quantum; NFR-09, ADR 0087), every
backup is sealed to that key as soon as it is written. The server holds only the public key: it can make backups, but
neither it nor anyone who copies the backups can read them. Only the private key, kept elsewhere, restores them. It
works with SQL Server and with Azure SQL, in Docker and on Windows, wherever ML-KEM is available
([post-quantum.md](post-quantum.md); the Docker image has it). Without the setting, backups are as before.

A sealed backup looks like this:

```text
backups/
├── nabu-20261213-020000/
│   ├── manifest.json                          readable: the contents, the checksums, and the key it is sealed to
│   └── files/sha256/0b017bd2....webp.npqe
├── nabu-20261213-020000-Nabu.bak.npqe
└── nabu-20261213-020000-NabuAudit.bak.npqe
```

- Each file, SQL Server's two database backups included, becomes `<file>.npqe`: a post-quantum envelope (ML-KEM-768,
  HKDF-SHA256 and AES-256-GCM, in 1 MiB chunks, so backups of many gigabytes are fine) bound to the file's name in the
  backup, so a sealed file cannot take the place of another, or of one from another backup, unnoticed. Each unsealed
  file is removed as soon as its sealed copy is written.
- `manifest.json` stays readable. Its checksums are those of the unsealed files, and its `sealed` part names the key:
  `"kem": "ML-KEM-768"` and `"publicKeySha256"`, the SHA-256 of the public key, which the backup command prints too.
  A sealed backup's manifest is version 2, so a Nabu from before sealed backups refuses it instead of failing half-way.
- Sealing keeps what is in a backup secret. It does not prove who made it: anyone with the public key can seal files,
  so keep write access to the backups as narrow as ever.
- The backup is sealed once it is complete, a file at a time: it needs room for its largest file twice.
- If ML-KEM is not available on the system, or the public key file is missing or is not an ML-KEM-768 public key, the
  backup stops before it writes anything, and says why.

### Make the key pair, and keep the private key elsewhere

Make the pair on the computer that will keep the private key, not on the server, for example with Nabu's image on any
machine with Docker:

```bash
mkdir -p keys && docker run --rm --user "$(id -u)" -v "$PWD/keys:/keys" ghcr.io/benringrose/nabu keys new-ml-kem /keys/backup-ml-kem-private.pem /keys/backup-ml-kem-public.pem
```

or with `nabu keys new-ml-kem <private-key-file> <public-key-file>` where Nabu is installed (on Windows,
`dotnet Nabu.Web.dll keys new-ml-kem ...`). Copy only `backup-ml-kem-public.pem` to the server. Keep the private key
safe, with a second copy: nobody can restore a sealed backup without it. Use another key pair than
`Storage__Encryption__MlKemPrivateKey` ([post-quantum.md](post-quantum.md#files-at-rest)), which is on the server.

### Docker

1. Put the public key in `deploy/secrets/backup-ml-kem-public.pem`, readable by the container's user
   (`sudo chown 1654 secrets/backup-ml-kem-public.pem`).
2. Give it to the `tools` service in `deploy/docker-compose.override.yml` ([install.md](install.md#secrets-in-files-docker-secrets);
   if you have none, create it with these lines):

   ```yaml
   services:
     tools:
       secrets:
         - source: backup_public_key
           target: backup-ml-kem-public.pem

   secrets:
     backup_public_key:
       file: ./secrets/backup-ml-kem-public.pem
   ```

3. In `deploy/.env`: `Backup__MlKemPublicKeyPath=/run/secrets/backup-ml-kem-public.pem`.

`docker compose --profile tools run --rm tools backup` then ends with:

```text
It is sealed with ML-KEM-768 to the public key with SHA-256 8833ca91...84b6: only its private key restores it.
Restore it with: restore nabu-20261213-020000 --ml-kem-private-key <private key file> --yes
```

**A shared folder.** Sealing needs Nabu to read SQL Server's database backups, and SQL Server is on another machine, so
the backup folder must be one folder that both see: a share (NFS or SMB) that SQL Server writes to as
`Backup__SqlServerPath` and that the `tools` service mounts as its `backups` volume, for example with a volume of the
`local` driver with `driver_opts` for NFS or CIFS in `docker-compose.override.yml`. The `tools` service runs as uid
1654, so it must be able to read the files SQL Server writes there. Once a database backup is sealed, Nabu deletes the
plaintext, or asks SQL Server to (`xp_delete_file`, which deletes only SQL Server backups); if that fails, it empties
the file to 0 bytes and the command warns, and if even that fails, it names the file still there unsealed and exits
with 1. Without a shared folder the backup removes itself and says why, rather than keep the database backups
unsealed.

**Restoring.** Bring the private key to the server for the restore only:

```bash
docker compose stop web
```

```bash
docker compose --profile tools run --rm -v "$PWD/backup-ml-kem-private.pem:/keys/backup-ml-kem-private.pem:ro" tools restore nabu-20261213-020000 --ml-kem-private-key /keys/backup-ml-kem-private.pem --yes
```

```bash
docker compose up -d
```

The key file must be readable by uid 1654 (`sudo chown 1654 backup-ml-kem-private.pem`); remove it from the server
afterwards. The private key can also be given as `Backup__MlKemPrivateKeyPath` (a path) or as the secret
`Backup__MlKemPrivateKey` (the PEM, as a Docker secret or an environment variable, never in a committed file), but
`--ml-kem-private-key` keeps it off the server between restores.

### What a restore of a sealed backup does

1. It reads the manifest and checks the private key against it. Without a key it says which one it needs:

   ```text
   The restore failed: Backup nabu-20261213-020000 is sealed with ML-KEM-768 (ADR 0087) to the public key with SHA-256 8833ca91...84b6. Give its private key: restore ... --ml-kem-private-key <file>, or set Backup:MlKemPrivateKeyPath. Nothing was restored.
   ```

   With another key, it gives both SHA-256s and restores nothing.
2. It opens every sealed file the restore needs and writes the unsealed copy beside it. Every one must open: if one is
   missing, has a byte changed, or was put in another file's place, it removes what it opened, restores nothing, and
   lists each problem:

   ```text
   The restore failed: Backup nabu-20261213-020000 is sealed, and not every file opens with this key, so nothing was restored:
   - nabu-20261213-020000-NabuAudit.bak.npqe: does not open with this key: it was changed, put in another file's place, or sealed to another key
   ```

3. Then it restores as for a backup that is not sealed, with every check above. The unsealed database backups are
   readable by everyone (mode 0644), as SQL Server, another user, reads them; they exist only during the restore, in
   the shared backup folder.
4. When it ends, whether it worked or not, it removes the unsealed copies. The sealed backup stays as it was.

`restore <name> --files-only --ml-kem-private-key <file> --yes` works the same way after Azure's point-in-time
restore, opening only the files.

## Without Docker

Set `ConnectionStrings__Admin` (an administrator's connection, as for `db provision`) and `Backup__Path` (where backups
go), then run `dotnet Nabu.Web.dll backup` and `dotnet Nabu.Web.dll restore <name> --yes`.

If SQL Server runs on another machine, it writes its backups to a folder of its own. Set `Backup__SqlServerPath` to
that folder as SQL Server sees it, and make it the same folder as `Backup__Path`, for example a share both can reach.
A sealed backup needs that: Nabu reads SQL Server's backups there to seal them, and removes a backup it cannot seal,
saying why.

| Setting | What it is |
|---|---|
| `Backup__Path` | Where backups go, as Nabu sees it. Default `data/backups` (`/backups` in the Docker image). |
| `Backup__SqlServerPath` | The same folder as SQL Server sees it. Empty: the same as `Backup__Path`. |
| `Backup__MlKemPublicKeyPath` | An ML-KEM-768 public key (PEM) to seal every backup to ([Sealed with ML-KEM](#sealed-with-ml-kem)). Not a secret. Empty: backups are not sealed. |
| `Backup__MlKemPrivateKeyPath` | The private key that opens sealed backups, for `restore`, unless `--ml-kem-private-key` names one. Keep it off the server. |
| `Backup__MlKemPrivateKey` | The same key as text. A secret: an environment variable or a secret file, never a committed file. Set this or the path, not both. |
