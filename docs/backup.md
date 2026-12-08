# Backing up and restoring Nabu

A backup holds everything Nabu keeps (DEP-09, ADR 0051):

- SQL Server's own backups of Nabu's database and its audit database. They are copy-only, so they do not disturb a
  backup routine your database administrator already runs.
- Every stored file (screenshots, exports), byte for byte. Encrypted files stay encrypted: keep
  `Storage__Encryption__Key` safe and apart from the backups, as nothing can open the files without it.
- A `manifest.json` that says what is in the backup and which version of Nabu made it.

To move one workspace to another server, or keep a copy of one workspace, use a workspace file instead
([workspace-export.md](workspace-export.md)): a backup always restores the whole server.

Backups go in the `backups` Docker volume, one folder per backup, named `nabu-yyyyMMdd-HHmmss`, with the database
backups beside the folders. The `tools` service runs the commands: it starts only when asked, and like `provision` it
is given the SQL Server administrator's password, which the web server never has.

## Backing up

```bash
docker compose --profile tools run --rm tools backup
```

The server keeps running. The command ends with the backup's name. Copy the volume's contents somewhere safe, for
example:

```bash
docker run --rm -v nabu_backups:/backups -v "$PWD":/out alpine tar czf /out/nabu-backups.tar.gz -C /backups .
```

To back up every night, run the first command from cron or a systemd timer, then copy the result off the server.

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

- **Older backups.** A backup made by an older version of Nabu can be restored: the server applies the newer database
  changes as it starts.
- **Newer backups.** A backup made by a newer version is refused: restore it with that version or a newer one.
- **Another server.** Restoring works on a new server too. Install Nabu with the same `deploy/.env` (the same
  `Storage__Encryption__Key`), copy the backup into its `backups` volume, then restore. Nabu's own login is linked to
  the restored databases again as part of the restore.
- **Extra files.** Files in the store that are not in the backup are left where they are; the storage clean-up removes
  them once nothing uses them.

## Without Docker

Set `ConnectionStrings__Admin` (an administrator's connection, as for `db provision`) and `Backup__Path` (where backups
go), then run `dotnet Nabu.Web.dll backup` and `dotnet Nabu.Web.dll restore <name> --yes`.

If SQL Server runs on another machine, it writes its backups to a folder of its own. Set `Backup__SqlServerPath` to
that folder as SQL Server sees it, and make it the same folder as `Backup__Path`, for example a share both can reach.
