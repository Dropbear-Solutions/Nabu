# Installing Nabu

To install on Windows Server with IIS instead, see [install-windows.md](install-windows.md).

This guide takes a Linux server with Docker to a working Nabu at your own HTTPS address. Allow about 15 minutes, plus
the time your network takes to download about 2 GB of images.

Nabu runs as two containers: the web server and SQL Server (with Full-Text Search). A third, short-lived container
("provision") prepares the databases before each start and exits. To keep the databases on **Azure SQL Database**
instead of the SQL Server container, see [Azure SQL Database](#azure-sql-database) below. None publishes a port on the host. People reach
Nabu through **one** of:

- **Cloudflare Tunnel**: no open ports, no certificate to manage. Needs a free Cloudflare account and a domain on
  Cloudflare.
- **Nginx** (or Nginx Proxy Manager) that you already run, which holds the TLS certificate.

HTTPS is required (SEC-10): Nabu refuses to start with a public address that is not `https://`.

## 1. What you need

| | |
|---|---|
| Server | 2 vCPU x64 (SQL Server's image is x64 only), 4 GB RAM, 20 GB disk plus room for screenshots |
| Software | Docker Engine 24 or later with the Compose plugin (`docker compose version`), and git |
| Address | A domain name for Nabu, for example `nabu.example.com` |
| Email | An SMTP server (or Microsoft 365, see [microsoft-setup.md](microsoft-setup.md)) for invitations and password resets |

Screenshots take about 150–400 KB per step: 1,000 guides of 20 steps need roughly 3–8 GB.

### Preparing a new Linux server (DEP-03)

On a fresh Ubuntu 24.04 LTS or Debian 12 server, as a user with `sudo`:

1. **Updates**, now and from now on (security updates install themselves):

   ```bash
   sudo apt-get update && sudo apt-get upgrade -y && sudo apt-get install -y unattended-upgrades git
   ```

   ```bash
   sudo dpkg-reconfigure -plow unattended-upgrades
   ```

2. **Docker Engine** with the Compose plugin, from Docker's own packages (the distribution's are often older); see
   <https://docs.docker.com/engine/install/> for your distribution. Then let your user run it, and log out and in:

   ```bash
   sudo usermod -aG docker "$USER"
   ```

3. **Docker's logs** are kept to a few files of 10 MB each, rather than growing until the disk is full. Create
   `/etc/docker/daemon.json` with:

   ```json
   { "log-driver": "json-file", "log-opts": { "max-size": "10m", "max-file": "5" } }
   ```

   ```bash
   sudo systemctl restart docker
   ```

4. **A firewall.** Nabu's containers publish no ports. With Cloudflare Tunnel the server needs no open port but SSH;
   with Nginx on the same server, also 80 and 443:

   ```bash
   sudo ufw allow OpenSSH && sudo ufw enable
   ```

   ```bash
   sudo ufw allow 80,443/tcp
   ```

5. **Memory.** SQL Server needs 2 GB of its own, and the Chromium that prints PDFs, started with Nabu so no PDF waits
   for it, keeps about 150 MB. On a server with 4 GB, add a swap file so a busy moment does not stop it: `sudo fallocate -l 4G /swapfile && sudo chmod 600 /swapfile && sudo mkswap /swapfile && sudo swapon /swapfile`,
   and add `/swapfile none swap sw 0 0` to `/etc/fstab`.

The clock must be right for sign-in and two-factor codes; Ubuntu and Debian keep it so (`timedatectl` shows
"System clock synchronized: yes").

## 2. Get Nabu

```bash
git clone https://github.com/benringrose/Nabu.git
```

```bash
cd Nabu/deploy && cp .env.example .env
```

To install a released version rather than the latest code, check out its tag first, for example
`git checkout v0.1.0`.

## 3. Fill in `.env`

Open `deploy/.env` in an editor. It is the only file you change, and it holds secrets: keep it private.

1. **Public address.** Set `PublicBaseUrl=https://nabu.example.com` (your address, with `https://`).
2. **SQL Server.** Set `MSSQL_ACCEPT_EULA=Y` to accept the
   [SQL Server licence terms](https://go.microsoft.com/fwlink/?linkid=857698), and choose a strong
   `MSSQL_SA_PASSWORD` (at least 8 characters with three of: upper case, lower case, digits, symbols; write any `$`
   as `$$`). Express edition is free and enough for most teams.

   Choose a second, different password for `NABU_DB_PASSWORD`, by the same rules (and avoid `;` and quotes). Nabu
   signs in to SQL Server with its own login, `nabu_app`, never as `sa`: the provision container creates that login,
   Nabu's database and a separate audit database, which Nabu can add to and read but never change (ADM-04). Only the
   provision container is given the `sa` password.

   With Azure SQL Database, fill in the Azure lines of section 2 instead of the `MSSQL_` ones: see
   [Azure SQL Database](#azure-sql-database).
3. **Sign-in.** To use local accounts only for now, set `Authentication__Microsoft__Enabled=false`. To add "Sign in
   with Microsoft" later, follow [microsoft-setup.md](microsoft-setup.md).
4. **Email.** For SMTP, set:

   ```dotenv
   Email__Provider=Smtp
   Email__FromAddress=nabu@example.com
   Email__Smtp__Host=smtp.example.com
   Email__Smtp__Port=587
   Email__Smtp__Security=StartTls
   Email__Smtp__Username=nabu@example.com
   Email__Smtp__Password=your-smtp-password
   ```

   For Microsoft 365, leave `Email__Provider=Graph` and follow [microsoft-setup.md](microsoft-setup.md).
5. **Encryption at rest (recommended).** Generate a key with `openssl rand -base64 32`, then set
   `Storage__Encryption__Enabled=true` and `Storage__Encryption__Key=<the key>`. It encrypts screenshots, exports and
   the sign-in key ring. **Back the key up somewhere safe, apart from the server**: without it nothing encrypted can be
   read and Nabu cannot start. Turn it on now: turning it off later is not supported.
6. **How people reach Nabu.** Keep one of the two blocks at the top of the file, as below.

### Option A: Cloudflare Tunnel

1. In the [Cloudflare dashboard](https://one.dash.cloudflare.com/), open **Zero Trust > Networks > Tunnels** and
   choose **Create a tunnel**. Pick **Cloudflared** and give it a name such as `nabu`.
2. Cloudflare shows install commands containing a long token after `--token`. Copy the token only (you do not need to
   run the commands: the `cloudflared` container does that).
3. Add a **public hostname**: your subdomain and domain (for example `nabu` and `example.com`), service type
   **HTTP**, URL **`web:8080`**. Save.
4. In `.env`, keep the Cloudflare block and paste the token:

   ```dotenv
   COMPOSE_FILE=docker-compose.yml:docker-compose.cloudflare.yml
   COMPOSE_PROFILES=cloudflare
   Proxy__Mode=cloudflare
   TUNNEL_TOKEN=eyJh...
   ```

Cloudflare creates the DNS record and the certificate. WebSockets, which show export progress, are on by default.

### Option B: your Nginx proxy

1. Find the Docker network your proxy container is on, with `docker network ls` (for Nginx Proxy Manager it is often
   `npm_default` or a network you created, such as `npm_proxy`).
2. In `.env`, comment out the Cloudflare block and keep the Nginx one:

   ```dotenv
   COMPOSE_FILE=docker-compose.yml:docker-compose.nginx.yml
   COMPOSE_PROFILES=nginx
   Proxy__Mode=nginx
   PROXY_NETWORK=npm_proxy
   ```

3. Point the proxy at `http://nabu-web:8080` for your address, with a valid certificate.

   - **Nginx Proxy Manager:** add a proxy host with scheme `http`, forward hostname `nabu-web`, port `8080`. Turn on
     **Websockets Support**. On the SSL tab, request a certificate and turn on **Force SSL**. On the Advanced tab
     add `client_max_body_size 100m;` (a screenshot can be up to 25 MB, a video on a page up to 90 MB).
   - **Nginx:** a server block like this one (the `map` goes in the `http` block):

     ```nginx
     map $http_upgrade $connection_upgrade { default upgrade; '' close; }

     server {
         listen 80;
         server_name nabu.example.com;
         return 301 https://$host$request_uri;
     }

     server {
         listen 443 ssl;
         http2 on;
         server_name nabu.example.com;
         ssl_certificate     /etc/ssl/nabu/fullchain.pem;
         ssl_certificate_key /etc/ssl/nabu/privkey.pem;
         client_max_body_size 100m;

         location / {
             proxy_pass http://nabu-web:8080;
             proxy_http_version 1.1;
             proxy_set_header Host $host;
             proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
             proxy_set_header X-Forwarded-Proto $scheme;
             proxy_set_header Upgrade $http_upgrade;
             proxy_set_header Connection $connection_upgrade;
         }
     }
     ```

Nabu trusts forwarded headers only from the proxy's network, which it detects (DEP-18).

### Secrets in files (Docker secrets)

You can keep Nabu's own secrets out of `.env` and give them to the web container as Docker secrets. Nabu reads every
file in `/run/secrets`, where Docker puts secrets, as a setting named after the file, with `__` for each level as in
an environment variable: a file named `Email__Smtp__Password` holds the SMTP password. A line break at the end is
ignored. A file wins over `.env`, `web.env` and `appsettings.json`, so the empty values `docker-compose.yml` passes for
settings you leave out of `.env` do not hide it. Files with a dot in their name, such as a certificate, are not read as
settings.

1. Put each secret in a file of its own in `deploy/secrets` (git ignores that folder), readable by the container's
   user only:

   ```bash
   mkdir -p secrets
   printf '%s' 'your-smtp-password' > secrets/smtp_password
   openssl rand -base64 32 | tr -d '\n' > secrets/encryption_key
   sudo chown 1654 secrets/* && sudo chmod 400 secrets/*
   ```

2. Create `deploy/docker-compose.secrets.yml` that gives them to Nabu under the settings' names:

   ```yaml
   services:
     web:
       secrets:
         - source: smtp_password
           target: Email__Smtp__Password
         - source: encryption_key
           target: Storage__Encryption__Key
     # Backups and restores read the files too, so they need the encryption key.
     tools:
       secrets:
         - source: encryption_key
           target: Storage__Encryption__Key

   secrets:
     smtp_password:
       file: ./secrets/smtp_password
     encryption_key:
       file: ./secrets/encryption_key
   ```

3. Add it to `COMPOSE_FILE` in `.env`, for example
   `COMPOSE_FILE=docker-compose.yml:docker-compose.cloudflare.yml:docker-compose.secrets.yml`, and leave those
   settings empty in `.env` (`Email__Smtp__Password=`), keeping `Storage__Encryption__Enabled=true`.

The same works for `Authentication__Microsoft__ClientSecret`, `Authentication__OidcProviders__0__ClientSecret`,
`AI__Default__ApiKey` and `Storage__AzureBlob__ConnectionString`. The SQL Server passwords (`MSSQL_SA_PASSWORD` and
`NABU_DB_PASSWORD`) stay in `.env`: Compose itself needs them to start SQL Server and to create Nabu's login. Outside
Docker, set `SecretFiles__Path` to another folder of such files (for example one only the IIS site's identity can
read).

## 4. Start Nabu

From the `deploy` folder:

```bash
docker compose up -d --build
```

The first start builds the SQL Server image and the web image (a few minutes), then creates the databases. Check that
both services are healthy (the provision container shows as exited, which is expected):

```bash
docker compose ps
```

If the web service keeps restarting, its log says which setting is wrong:

```bash
docker compose logs web
```

## 5. Create the first account

Until the first account exists, the web server writes a one-time setup code to its log:

```bash
docker compose logs web | grep -i "setup code"
```

Open the address it shows (`https://nabu.example.com/setup`), enter the code, and create your account and your
workspace. You are the workspace owner.

## 6. Next steps

- **Invite colleagues:** open **Members** in the top bar and use **Invite someone**. They get an email with a link.
- **Install the browser extension** and point it at your address: see [extension.md](extension.md).
- **Sign in with Microsoft** (optional): see [microsoft-setup.md](microsoft-setup.md).
- **Two-factor sign-in, other identity providers** (Keycloak, Okta, Google, Authentik, ...) **or no passwords at
  all** (optional): see [sign-in.md](sign-in.md).
- **Choose what is hidden in guides** (email addresses, card numbers, your own patterns...) and whether original
  screenshots are kept: open **Redaction** in the top bar, and see [redaction.md](redaction.md).
- **Post-quantum protection** of traffic (TLS key exchange) and files: see [post-quantum.md](post-quantum.md).

## Azure SQL Database

Nabu's two databases can be on Azure SQL Database rather than in the SQL Server container (ADR 0086). Everything else
is the same: the web server, its files, the proxy and the commands. Azure SQL keeps the databases' backups itself.

**1. Make the server and the two databases.** Nabu does not create databases on Azure SQL Database, because a
database's service tier sets its price, and that is your choice. With the Azure CLI (or the same in the Azure portal):

```bash
az sql server create --name nabu-sql --resource-group nabu --location westeurope --admin-user nabuadmin --admin-password '<a strong password>'
```

```bash
az sql db create --server nabu-sql --resource-group nabu --name Nabu --edition GeneralPurpose --compute-model Serverless --family Gen5 --capacity 2 --auto-pause-delay 60 --backup-storage-redundancy Local
```

```bash
az sql db create --server nabu-sql --resource-group nabu --name NabuAudit --edition Basic --backup-storage-redundancy Local
```

The tiers above are examples (a serverless database that pauses when unused, and the cheapest tier for the audit log,
which only grows): choose the ones that suit you. Full-Text Search is part of every tier. Keep the names `Nabu` and
`NabuAudit`, or set `NABU_DB_NAME` and `NABU_AUDIT_DB_NAME` in `.env`.

**2. Let the server in.** Allow your Docker host's public address through the Azure SQL server's firewall:

```bash
az sql server firewall-rule create --server nabu-sql --resource-group nabu --name nabu-docker-host --start-ip-address 203.0.113.10 --end-ip-address 203.0.113.10
```

or, better, reach the server through a private endpoint in the host's virtual network.

**3. Fill in `.env`.** In section 1, put `docker-compose.azure-sql.yml` in place of `docker-compose.yml`:

```dotenv
COMPOSE_FILE=docker-compose.azure-sql.yml:docker-compose.cloudflare.yml
```

(`docker-compose.azure-sql.yml:docker-compose.nginx.yml` for Nginx, and add `docker-compose.entra-certificate.yml` as
before.) In section 2, set `AZURE_SQL_SERVER=nabu-sql.database.windows.net`, `AZURE_SQL_ADMIN_USER` and
`AZURE_SQL_ADMIN_PASSWORD` (the server admin you chose above) and a new `NABU_DB_PASSWORD`. Leave the `MSSQL_` lines
empty: they are not used.

**4. Start Nabu** as in [step 4](#4-start-nabu). The provision container signs in as the server admin, creates Nabu's
own login (`nabu_app`) on the server and its users in both databases, with the same rights as on SQL Server: Nabu can
add to the audit log and read it, never change it. Only the provision and tools containers are given the admin's
password. Nabu connects with encryption on and Azure's certificate checked, and retries when Azure moves a database.

**Microsoft Entra identities.** Nabu can also sign in to Azure SQL as a managed identity or an app registration,
with no password. Give the settings as [Docker secrets](#secrets-in-files-docker-secrets), which win over the Compose
file's: one file per setting in `deploy/secrets`, given to the provision, web and tools services under these names:

| Secret | Holds |
|---|---|
| `ConnectionStrings__Default` | `Server=tcp:nabu-sql.database.windows.net,1433;Database=Nabu;Authentication=Active Directory Managed Identity;Encrypt=True` (a user-assigned identity adds `User Id=<its client ID>`) |
| `ConnectionStrings__Audit` | the same with `Database=NabuAudit` |
| `Database__AppLogin` | the identity's name as Entra ID shows it |
| `ConnectionStrings__Admin` (provision and tools only) | an Entra administrator of the server, for example `Server=tcp:nabu-sql.database.windows.net,1433;Database=master;Authentication=Active Directory Service Principal;User Id=<app ID>;Password=<secret>;Encrypt=True` |

Only an Entra sign-in can add Entra users, so the administrator must be one. The provision container then creates the
identity's users in both databases (`CREATE USER ... FROM EXTERNAL PROVIDER`), with the same rights, and no SQL login.
Compose still wants `NABU_DB_PASSWORD`, `AZURE_SQL_ADMIN_USER` and `AZURE_SQL_ADMIN_PASSWORD` filled in; with these
secrets they are not used.

**Backups** keep the files and record the time to restore the databases to: see
[backup.md](backup.md#azure-sql-database).

## Backups and upgrades

Nabu backs itself up: both databases and every stored file, in one folder ([backup.md](backup.md)):

```bash
docker compose --profile tools run --rm tools backup
```

Copy the backup somewhere else, with `deploy/.env` (above all `Storage__Encryption__Key` if you turned encryption on:
without it the files cannot be read).

### Every night

A systemd timer backs up at night and keeps two weeks of backups. Create
`/etc/systemd/system/nabu-backup.service` (with the path of your `deploy` folder):

```ini
[Unit]
Description=Back up Nabu
Requires=docker.service
After=docker.service

[Service]
Type=oneshot
WorkingDirectory=/home/nabu/Nabu/deploy
ExecStart=/usr/bin/docker compose --profile tools run --rm tools backup
ExecStartPost=/usr/bin/find /var/lib/docker/volumes/nabu_backups/_data -maxdepth 1 -name 'nabu-*' -mtime +14 -exec rm -rf {} +
```

and `/etc/systemd/system/nabu-backup.timer`:

```ini
[Unit]
Description=Back up Nabu every night

[Timer]
OnCalendar=*-*-* 02:30:00
RandomizedDelaySec=20m
Persistent=true

[Install]
WantedBy=timers.target
```

```bash
sudo systemctl daemon-reload && sudo systemctl enable --now nabu-backup.timer
```

`systemctl list-timers nabu-backup` shows the next run and `journalctl -u nabu-backup` the last one. Copy
`/var/lib/docker/volumes/nabu_backups/_data` off the server after each run, for example with `rsync` or `rclone` from
another timer: a backup on the same disk does not survive the disk.

To upgrade, read the release notes, back up, then:

```bash
git pull
```

```bash
docker compose up -d --build
```

Database changes are applied when the web server starts (`Database__AutoMigrate=true`, the default).
Version-specific steps are in [upgrading.md](upgrading.md).

## Nabu's commands

Nabu has a few commands for the server's operator: backups, moving files to Azure, workspace files, help for people
who are locked out, and background work that failed. In the Docker image they are run by `nabu`, with the container's own settings:

```bash
docker compose exec web nabu storage migrate --from LocalDisk --to AzureBlob
```

| Command | What it does | Where to run it |
|---|---|---|
| `backup`, `restore <name> --yes` | Backs up and restores both databases and every stored file ([backup.md](backup.md)) | `docker compose --profile tools run --rm tools backup`: they need the SQL Server administrator, which only the `tools` service is given |
| `storage migrate [--from <store>] --to <store>` | Copies the stored files to Azure Blob storage, or back ([storage.md](storage.md)) | `docker compose exec web nabu ...` |
| `workspace export`, `workspace import` | Workspace files ([workspace-export.md](workspace-export.md)) | `docker compose exec web nabu ...` |
| `user export`, `user erase`, `user reset-2fa`, `user sign-out` | People's data and sign-ins ([upgrading.md](upgrading.md), [sign-in.md](sign-in.md)) | `docker compose exec web nabu ...` |
| `jobs list [--all]`, `jobs retry <ID>`, `jobs retry --failed --yes` | Background work that failed, and trying it again ([below](#background-work-that-failed-nfr-08)) | `docker compose exec web nabu ...` |
| `keys new-ml-kem <private-key-file> <public-key-file>` | Makes an ML-KEM key pair, to seal stored files post-quantum as well ([post-quantum.md](post-quantum.md)) | `docker compose run --rm --no-deps -v "$PWD/secrets:/keys" web keys new-ml-kem /keys/...` |

`nabu <command>` is the same as `dotnet Nabu.Web.dll <command>`, the image's entry point, so
`docker compose run --rm web <command>` runs a command in a new container when the server is stopped. On Windows
Server, `Invoke-NabuCommand.ps1` runs them ([install-windows.md](install-windows.md)).

## Background work that failed (NFR-08)

Nabu does slow work in the background: making guides from recordings, preparing screenshots, exports, email, webhooks,
and passing events on to the audit log, notifications and webhooks. Each job is tried several times, waiting longer
each time, and survives restarts. A job that fails every time is kept, not lost. To see those:

```bash
docker compose exec web nabu jobs list
```

Each failed job is listed with its ID, type, attempts, when it failed, its workspace and its last error, newest first;
`jobs list --all` first counts the jobs waiting, running and failed, by type. Once what stopped them is fixed (a full
disk, a mail server that turned Nabu away), put one or all of them back in the queue with their attempts reset. The
running server takes them within seconds:

```bash
docker compose exec web nabu jobs retry 01a25ea2-74a7-73a1-badb-e68417fb55cc
docker compose exec web nabu jobs retry --failed --yes
```

The commands end with 0 when done, 1 when the ID is not a failed job, 2 when the command is mistyped, and 3 when some
jobs cannot be tried again because what they were for is gone (the output says which and why). Each job put back is
recorded in the audit log.

The Owners and Admins of a workspace see its work that failed in the last 30 days on its **Dashboard**, with **Try
again**. A recording whose guide could not be made keeps its screenshots for 7 days, so it can be tried again until
then. An event that could not be passed on to the audit log, notifications and webhooks (after about four hours of
tries) is passed on again by itself 6 hours later (`Outbox__RedeliverAfter`), and again after each failure, for up to
30 days after it happened (later, `jobs retry` still can); each of them records it once.

## Servers without internet access (DEP-12)

Nabu needs no internet at runtime: its scripts and styles are part of the image (no CDN), it sends no telemetry,
screenshots are read (OCR) and PDFs printed by programs inside the image, and nothing is downloaded after the start.
Only the features that talk to a cloud service need one: "Sign in with Microsoft" and Microsoft Graph email. On an
isolated network, use local accounts or your own OpenID Connect provider ([sign-in.md](sign-in.md)) and your own SMTP
server. Webhooks to your own systems need their hosts in `Webhooks__AllowedPrivateHosts` (webhooks only reach public
addresses otherwise).

Pages can show YouTube and Vimeo videos, which readers' browsers load from those sites when they press play. On an
isolated network, set `Pages__AllowExternalVideos=false` in `deploy/web.env`: the page editor then offers uploaded MP4
videos only, Nabu refuses YouTube and Vimeo addresses, and videos of those sites that pages already hold are not shown
(readers see a note instead). The air-gapped Compose file (`deploy/docker-compose.airgap.yml`) sets it for you, and
its test checks that a YouTube address is refused.

1. On a computer with internet access, get the images and save them to a file:

   ```bash
   docker compose build && docker save -o nabu-images.tar ghcr.io/benringrose/nabu:latest nabu-sqlserver-fts:2025
   ```

2. Copy `nabu-images.tar` and the `Nabu` folder to the server, then load the images there:

   ```bash
   docker load -i nabu-images.tar
   ```

3. Fill in `.env` as above with `Authentication__Microsoft__Enabled=false`, `Email__Provider=Smtp` and your SMTP
   server, choose the Nginx option (your proxy holds the certificate), and start with `docker compose up -d`
   (without `--build`).

Upgrades work the same way: save and load the new version's images.

**How this is tested.** Every pull request runs two checks in CI on Docker networks with no route to the internet at
all; each first proves that a connection to a public address fails:

- `eng/airgap/run.sh` runs this setup, the real image with its Compose files: it creates the first account, records a
  guide whose screenshot is read on the server, exports it to PDF and sends an invitation to a local mail server.
- `eng/airgap/run-e2e.sh` runs the whole end-to-end test suite: the web app, the browser extension in Chromium and
  Firefox, accessibility checks, sharing, exports, comments and the rest, in one container with the browsers, beside
  SQL Server.

What neither covers, because it needs the internet by nature: "Sign in with Microsoft", Microsoft Graph email, cloud
AI providers (the tests use a stand-in, as an [Ollama](ai.md) server on your network would be) and playing YouTube or
Vimeo videos. On Windows Server, the install script downloads Playwright's Chromium for PDF export when the server has
no Microsoft Edge; without internet access, install Edge first ([install-windows.md](install-windows.md)).

## Reading screenshots (OCR)

To find sensitive data in screenshots ([redaction.md](redaction.md)), Nabu reads them with the Tesseract program, on
your server only. The Docker image includes Tesseract 5 with English. For text in other languages, add their language
data to the image (such as `tesseract-ocr-deu` in `deploy/Dockerfile`) and set `Redaction__Ocr__Languages=eng+deu` in
`deploy/web.env`.

Running Nabu without Docker, install Tesseract 5 and its English data on the server (on Debian and Ubuntu,
`sudo apt-get install tesseract-ocr tesseract-ocr-eng`), or set `Redaction__Ocr__Command` to where `tesseract` is.
Without it, or with `Redaction__Ocr__Enabled=false`, nothing in screenshots is found and only step text is masked; each
workspace's Redaction page says so.

## Settings you may want to change

Most settings have sensible defaults in `src/Nabu.Web/appsettings.json`. Override any of them with an environment
variable in `deploy/web.env` (create it next to `.env`; like `.env`, git ignores it), using `__` for each level, for
example:

| Setting | Default | What it does |
|---|---|---|
| `Authentication__LocalAccounts__AllowSelfRegistration` | `false` | Let people create accounts without an invitation |
| `Authentication__LocalAccounts__Require2fa` | `false` | Everyone who signs in with a password must use two-factor sign-in ([sign-in.md](sign-in.md)) |
| `Authentication__LocalAccounts__Enabled` | `true` | `false` turns passwords off: people sign in with Microsoft or another provider only ([sign-in.md](sign-in.md)) |
| `Audit__ServerWorkspace` | the only workspace | The slug of the workspace (as in `/w/{slug}`) whose Owners also see failed sign-ins that match no account: an address no account has, or someone a sign-in provider vouched for whom Nabu turned away. With several workspaces and none named, nobody sees them (ADR 0084) |
| `Storage__DeletedGuideRetentionDays` | `30` | Days a deleted guide is kept before it is removed for good |
| `Storage__Provider` | `LocalDisk` | `AzureBlob` keeps screenshots and exports in Azure Storage instead of the `blobs` volume ([storage.md](storage.md)) |
| `Storage__LocalDisk__RootPath` | `/data/blobs` | The folder that holds the files (the `blobs` volume in Docker). `Storage__RootPath` is its old name and still works |
| `Notifications__DigestHour` | `8` | The hour (0 to 23), in each person's own time zone, at which the daily notification digest is emailed |
| `Analytics__ViewRetentionDays` | `90` | Days single readings of guides are kept ([analytics.md](analytics.md)); daily counts are kept as long as the guide |
| `Webhooks__AllowedPrivateHosts__0` (`__1`, ...) | none | Hosts on your own network that webhooks may reach ([api.md](api.md#webhooks-adr-0065)); others must be public addresses. `*` allows every host, the cloud metadata address included |
| `Webhooks__AllowPrivateNetworkTargets` | `false` | `true` lets webhooks reach every address on a private network (10.x, 172.16-31.x, 192.168.x, 100.64-127.x and IPv6 unique local addresses); loopback and link-local addresses, the cloud metadata address among them, still need their host listed |
| `Webhooks__AllowHttp` | `false` | Allow `http://` webhook addresses (messages and signatures would cross the network readable) |
| `Webhooks__DeliveryRetentionDays` | `30` | Days the webhooks' logs are kept |
| `Webhooks__Workers` | `2` | Workers per server that send webhooks and nothing else, so a slow receiver holds up no other work |
| `Outbox__RedeliverAfter` | `06:00:00` | An event not yet passed on to the audit log, notifications and webhooks this long after it happened, and after its delivery last failed, is passed on again ([above](#background-work-that-failed-nfr-08)) |
| `Pages__AllowExternalVideos` | `true` | Let pages show YouTube and Vimeo videos; `false` on servers with no route out, where only uploaded MP4 videos are offered (PAG-02) |
| `Pages__MaxVideoMegabytes` | `90` | The largest video that can be uploaded to a page |
| `Export__PdfEnabled` | `true` | Offer PDF export (needs the Chromium that the image includes; it starts with Nabu and stays running). Word, HTML and Markdown exports need nothing else. |
| `Export__StartChromiumAtStartup` | `true` | Start Chromium a few seconds after Nabu starts, so the first PDF does not wait for it; `false` starts it with the first PDF. |
| `Redaction__Ocr__Enabled` | `true` | Read screenshots on the server to find personal data to blur (Tesseract, included in the image; nothing leaves the server). `false` masks step text only ([redaction.md](redaction.md)) |
| `Redaction__Ocr__Engine` | `Tesseract` | The OCR program; `None` turns OCR off, as `Redaction__Ocr__Enabled=false` does |
| `Redaction__Ocr__Languages` | `eng` | Tesseract languages, joined with `+` (such as `eng+deu`); each needs its language data installed in the image |
| `Redaction__Ocr__TessdataPath` | none | A folder of Tesseract language data (`eng.traineddata`...) to use instead of the data installed with Tesseract |
| `Telemetry__Enabled`, `Telemetry__OtlpEndpoint` | `false`, none | Send traces, metrics and logs to an OpenTelemetry collector ([observability.md](observability.md)) |
| `Identity__Password__RequiredLength` | `12` | Minimum password length for local accounts (at least 8); no upper case, digits or symbols are required, and guessable passwords are turned down ([sign-in.md](sign-in.md#passwords)) |
| `Identity__Password__BlockListPath` | none | A text file of more passwords and words to turn down, one on each line |
| `Identity__Password__BreachedPasswordCheck__Enabled` | `false` | Turn down passwords found in Have I Been Pwned's breach list. Sends the first 5 characters of each new password's SHA-1 hash to `api.pwnedpasswords.com`; accepts the password if the service does not answer ([sign-in.md](sign-in.md#breached-passwords)) |
| `Identity__Sessions__IdleTimeout` | `14.00:00:00` | A sign-in not used for this long ends ([sign-in.md](sign-in.md#sessions-and-signing-in-again)) |
| `Identity__Sessions__AbsoluteLifetime` | `30.00:00:00` | A sign-in ends this long after it began, however much it is used |
| `Identity__Sessions__ReauthenticationWindow` | `00:15:00` | Signing other browsers out, creating tokens and changing sign-in methods need a sign-in this recent |
| `Hsts__IncludeSubDomains` | `true` | HSTS (a year) covers subdomains too; set `false` if sites under your domain are still served over HTTP |
| `RateLimiting__ShareLinkPermitLimit` | `600` | Share-link page views a minute from one address |
