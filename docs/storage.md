# Where Nabu keeps its files

Screenshots, renditions, exports and recordings in progress are files; everything else is in SQL Server. Nabu keeps
the files on the local disk (the `blobs` Docker volume) or in Azure Blob storage (DEP-06, ADR 0050). Either way they
can be encrypted at rest with a key only the server has (`Storage__Encryption__Enabled` and `Storage__Encryption__Key`,
SEC-10); the storage then holds sealed bytes only. With an ML-KEM key as well (`Storage__Encryption__MlKemPrivateKeyPath`
or `Storage__Encryption__MlKemPrivateKey`), new files are sealed with both keys, post-quantum
([post-quantum.md](post-quantum.md), "Files at rest").

## Local disk (the default)

Nothing to set. Back up the `blobs` volume with the database ([install.md](install.md), "Backups and upgrades").
Without Docker, `Storage__LocalDisk__RootPath` names the folder (`/data/blobs` unless you change it).

## Azure Blob storage

1. Create a storage account and a container (Nabu creates the container if it may).
2. Choose how Nabu signs in to it:
   - **The server's Azure identity** (managed identity on an Azure VM or App Service, workload identity on AKS, or the
     environment's credentials): no secret to keep. Give the identity the **Storage Blob Data Contributor** role on
     the container, and set
     ```bash
     Storage__Provider=AzureBlob
     Storage__AzureBlob__AccountUrl=https://youraccount.blob.core.windows.net
     Storage__AzureBlob__ContainerName=nabu
     ```
     `Storage__AzureBlob__UseManagedIdentity` is `true` unless you set it to `false`, which needs a connection string.
   - **A connection string**, with the account key or a shared access signature. It is a secret: put it in
     `deploy/web.env` or a Docker secret as `Storage__AzureBlob__ConnectionString`, never in `appsettings.json` (the CI
     check refuses one that is committed).
   Servers set up before v1 may use `Storage__AzureBlob__ServiceUri` and `Storage__RootPath`, the old names of
   `AccountUrl` and `LocalDisk__RootPath`. They still work, and win while they are set; Nabu warns at start-up until
   you move them.
3. Start Nabu. The readiness check (`/health/ready`) writes, reads and deletes a small file to prove the store works.

## Moving files to Azure, or back

`storage migrate` copies every file from the store the server uses to the other one, byte for byte. Encrypted files
stay sealed, as the same keys open them wherever they are. Each copy is read back and its SHA-256 compared; a file
the new store already has is compared the same way and copied again if it differs; and nothing is deleted from the
old store.

1. Add the Azure settings above, but leave `Storage__Provider` as it is, and restart.
2. Copy while the server runs (it copies almost everything):
   ```bash
   docker compose exec web nabu storage migrate --from LocalDisk --to AzureBlob
   ```
3. Stop the server, run the same command once more with
   `docker compose run --rm web storage migrate --from LocalDisk --to AzureBlob` (it copies only what was added
   meanwhile), set `Storage__Provider=AzureBlob`, and start the server.
4. Once you are satisfied, delete the old `blobs` volume.

On Windows Server, run `.\Invoke-NabuCommand.ps1 storage migrate --from LocalDisk --to AzureBlob` instead
([install-windows.md](install-windows.md)). Without Docker or the Windows script, `nabu` is
`dotnet Nabu.Web.dll`, run with the server's settings.

`--from` names the store the files are in now, and must be the one the server uses (`Storage__Provider`): the command
refuses another and says which it is. It may be left out. The command can be run as often as needed: a file the target
already has is left alone. It ends with the number of files copied, already there, and failed; run it again to retry
failures (the log names them). `--from AzureBlob --to LocalDisk`, on a server that uses Azure, moves the files back.
