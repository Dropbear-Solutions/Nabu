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

To move one workspace to another server, or keep a copy of one workspace, use a workspace file instead
([workspace-export.md](workspace-export.md)): a backup always restores the whole server.

Backups go in the `backups` Docker volume, one folder per backup, named `nabu-yyyyMMdd-HHmmss`, with the database
backups beside the folders (`nabu-yyyyMMdd-HHmmss-Nabu.bak` and `nabu-yyyyMMdd-HHmmss-NabuAudit.bak`). The `tools`
service runs the commands: it starts only when asked, and like `provision` it is given the SQL Server administrator's
password, which the web server never has.

## Backing up

```bash
docker compose --profile tools run --rm tools backup
```

The server keeps running. The command ends with the backup's name. Copy the volume's contents somewhere safe, for
example:

```bash
docker run --rm -v nabu_backups:/backups -v "$PWD":/out alpine tar czf /out/nabu-backups.tar.gz -C /backups .
```

Always copy a backup's folder together with its two `.bak` files: a restore needs all three.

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

### Windows Server (IIS)

A scheduled task runs `Invoke-NabuCommand.ps1 backup` every night ([install-windows.md](install-windows.md)). The task
must run as a Windows account that is a SQL Server administrator, as the backup signs in to SQL Server as that account,
and with the highest privileges, as the script needs them. `SYSTEM` is not enough: it is not a SQL Server
administrator unless you made it one.

1. Copy `Invoke-NabuCommand.ps1` to `C:\Nabu`, and create `C:\Nabu\Backup-Nabu.ps1`, which backs up and then removes
   backups older than 14 days:
   ```powershell
   & 'C:\Nabu\Invoke-NabuCommand.ps1' backup
   if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
   Get-ChildItem 'C:\Nabu\data\backups' -Filter 'nabu-*' |
       Where-Object LastWriteTime -lt (Get-Date).AddDays(-14) |
       Remove-Item -Recurse -Force
   ```
2. In Windows PowerShell as Administrator, register the task. It asks for the password of the account it runs as, and
   Windows keeps it; it is not written anywhere else:
   ```powershell
   Unblock-File C:\Nabu\Invoke-NabuCommand.ps1, C:\Nabu\Backup-Nabu.ps1
   $account = Get-Credential -Message 'The account the backup runs as (a SQL Server administrator)'
   $action = New-ScheduledTaskAction -Execute 'powershell.exe' -WorkingDirectory 'C:\Nabu' `
       -Argument '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File C:\Nabu\Backup-Nabu.ps1'
   $trigger = New-ScheduledTaskTrigger -Daily -At '02:30'
   $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Hours 4)
   Register-ScheduledTask -TaskName 'Nabu backup' -Action $action -Trigger $trigger -Settings $settings -RunLevel Highest `
       -User $account.UserName -Password $account.GetNetworkCredential().Password
   ```
3. Try it at once with `Start-ScheduledTask -TaskName 'Nabu backup'`. A new folder appears in `C:\Nabu\data\backups`,
   and `Get-ScheduledTaskInfo -TaskName 'Nabu backup'` shows `LastTaskResult` 0. Task Scheduler's history shows each
   run.
4. Copy `C:\Nabu\data\backups` off the server after each run, for example with a second task that runs
   `robocopy C:\Nabu\data\backups \\backup01\nabu /MIR`.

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

On Windows Server, `.\Invoke-NabuCommand.ps1 restore nabu-20261207-120000 --yes` stops and starts the site itself.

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
- **Another server.** Restoring works on a new server too. Install Nabu with the same `deploy/.env` (the same
  `Storage__Encryption__Key`), copy the backup into its `backups` volume, then restore. Nabu's own login is linked to
  the restored databases again as part of the restore.
- **Extra files.** Files in the store that are not in the backup are left where they are; the storage clean-up removes
  them once nothing uses them. Files in the backup's folder that its manifest does not list are not restored.

**How the database backups are checked.** SQL Server writes the database backups, and in Docker only SQL Server may
read them, so SQL Server works out their SHA-256 too, as it reads them in full. It cannot for a backup larger than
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

## Without Docker

Set `ConnectionStrings__Admin` (an administrator's connection, as for `db provision`) and `Backup__Path` (where backups
go), then run `dotnet Nabu.Web.dll backup` and `dotnet Nabu.Web.dll restore <name> --yes`.

If SQL Server runs on another machine, it writes its backups to a folder of its own. Set `Backup__SqlServerPath` to
that folder as SQL Server sees it, and make it the same folder as `Backup__Path`, for example a share both can reach.
